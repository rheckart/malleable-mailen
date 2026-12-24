using System.Globalization;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.AI;

public sealed record RuleExecutionOptions(
    string Target = "desktop",
    string? AccountId = null,
    IReadOnlyCollection<string>? OnlyMessageIds = null,
    bool FlushOutbox = true,
    bool ReprocessPreviouslyDeclined = false,
    int MaxThreadsPerAccount = 100);

public sealed record AccountRuleExecutionSummary(
    string AccountId,
    string Email,
    int ScannedMessages,
    int MatchedRuleCount,
    int LabeledByRules,
    int LabeledByDecision,
    int LabeledByFallback,
    int LeftUnlabeled,
    int SkippedAlreadyProcessed,
    IReadOnlyList<string> Errors)
{
    public int TotalLabeled => LabeledByRules + LabeledByDecision + LabeledByFallback;
}

public sealed record RuleExecutionReport(
    IReadOnlyList<AccountRuleExecutionSummary> Accounts,
    double ElapsedMs)
{
    public int TotalScanned => Accounts.Sum(a => a.ScannedMessages);
    public int TotalLabeled => Accounts.Sum(a => a.TotalLabeled);
    public int TotalDecision => Accounts.Sum(a => a.LabeledByDecision);
    public int TotalFallback => Accounts.Sum(a => a.LabeledByFallback);
    public int TotalRuleLabeled => Accounts.Sum(a => a.LabeledByRules);
    public int TotalLeftUnlabeled => Accounts.Sum(a => a.LeftUnlabeled);
    public bool HasErrors => Accounts.Any(a => a.Errors.Count > 0);

    public string FormatSummary()
    {
        if (Accounts.Count == 0)
            return "No enabled accounts to process.";

        var parts = new List<string>(Accounts.Count);
        foreach (var a in Accounts)
        {
            var errSuffix = a.Errors.Count > 0 ? $", {a.Errors.Count} error(s)" : string.Empty;
            parts.Add($"{a.Email}: {a.ScannedMessages} scanned, {a.LabeledByDecision} decision, {a.LabeledByFallback} fallback, {a.LabeledByRules} rule, {a.LeftUnlabeled} unlabeled{errSuffix}");
        }
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// Shared live rule and two-stage AI labeling engine for both Mailien Desktop and Mailien.Server.
/// Evaluates enabled WorkspaceSpec rules per account independently, pushes label mutations back to
/// Gmail/Fastmail via ISyncEngine, and records mailien.auto_label annotations for idempotency.
/// </summary>
public sealed class WorkspaceRuleExecutionEngine : IDisposable
{
    public const string AutoLabelAnnotationNamespace = "mailien.auto_label";
    public const int DefaultMaxClassifyPerAccount = 25;

    private readonly ILocalStore _store;
    private readonly ISyncEngine _syncEngine;
    private readonly TwoStageEmailLabelClassifier _classifier;
    private readonly RoslynScriptCompiler _compiler;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public WorkspaceRuleExecutionEngine(
        ILocalStore store,
        ISyncEngine syncEngine,
        TwoStageEmailLabelClassifier classifier,
        RoslynScriptCompiler? compiler = null,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _compiler = compiler ?? new RoslynScriptCompiler();
        _time = timeProvider ?? TimeProvider.System;
    }

    public static bool MatchesTarget(string? runOn, string target)
    {
        if (string.IsNullOrWhiteSpace(runOn))
            return string.Equals(target, "desktop", StringComparison.OrdinalIgnoreCase);

        return string.Equals(runOn, "both", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(runOn, target, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<RuleExecutionReport> ExecuteAsync(
        WorkspaceSpec spec,
        RuleExecutionOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var opts = options ?? new RuleExecutionOptions();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var eligibleRules = spec.Rules
                .Where(r => r.Enabled &&
                            MatchesTarget(r.RunOn, opts.Target) &&
                            (string.Equals(r.On, "message.received", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(r.On, "schedule.cron", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (eligibleRules.Count == 0)
                return new RuleExecutionReport([], sw.Elapsed.TotalMilliseconds);

            var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
            var targetAccounts = accounts
                .Where(a => a.Enabled && (string.IsNullOrWhiteSpace(opts.AccountId) || string.Equals(a.Id, opts.AccountId, StringComparison.Ordinal)))
                .ToList();

            if (targetAccounts.Count == 0)
                return new RuleExecutionReport([], sw.Elapsed.TotalMilliseconds);

            var compiledRules = new List<(RuleSpec Rule, CompiledScript<IMailienCompiledRule>? Script)>();
            var compileErrors = new List<string>();
            try
            {
                foreach (var rule in eligibleRules)
                {
                    CompiledScript<IMailienCompiledRule>? compiled = null;
                    if (!string.IsNullOrWhiteSpace(rule.Script))
                    {
                        var res = _compiler.CompileRule(rule.Script);
                        if (!res.Success)
                        {
                            compileErrors.Add($"Rule '{rule.Id}' compile failed: {string.Join("; ", res.Diagnostics.Select(d => d.Message))}");
                            continue;
                        }
                        compiled = res.Script;
                    }
                    compiledRules.Add((rule, compiled));
                }

                // Shared contact & calendar context across accounts
                var now = _time.GetUtcNow();
                var contacts = await _store.GetContactsAsync(limit: 1000, ct: ct).ConfigureAwait(false);
                var contactMap = new Dictionary<string, ContactRecord>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in contacts)
                {
                    foreach (var em in c.Emails)
                    {
                        if (!string.IsNullOrWhiteSpace(em))
                            contactMap.TryAdd(em.Trim(), c);
                    }
                }

                var events = await _store.GetCalendarEventsAsync(now.AddDays(-1), now.AddDays(30), ct: ct).ConfigureAwait(false);
                var meetings = events
                    .SelectMany(e => e.AttendeeEmails.Select(a => (a, e.Start, e.End)))
                    .ToList();
                var calendarView = new CalendarView(meetings, now);

                var summaries = new List<AccountRuleExecutionSummary>(targetAccounts.Count);
                foreach (var account in targetAccounts)
                {
                    ct.ThrowIfCancellationRequested();
                    var summary = await ExecuteForAccountAsync(
                        account,
                        compiledRules,
                        compileErrors,
                        contactMap,
                        calendarView,
                        now,
                        opts,
                        ct).ConfigureAwait(false);
                    summaries.Add(summary);
                }

                return new RuleExecutionReport(summaries, sw.Elapsed.TotalMilliseconds);
            }
            finally
            {
                foreach (var (_, script) in compiledRules)
                    script?.Dispose();
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<AccountRuleExecutionSummary> ExecuteForAccountAsync(
        AccountRecord account,
        IReadOnlyList<(RuleSpec Rule, CompiledScript<IMailienCompiledRule>? Script)> compiledRules,
        IReadOnlyList<string> compileErrors,
        IReadOnlyDictionary<string, ContactRecord> contactMap,
        CalendarView calendarView,
        DateTimeOffset now,
        RuleExecutionOptions opts,
        CancellationToken ct)
    {
        var errors = new List<string>(compileErrors);
        int scanned = 0;
        int matchedRulesCount = 0;
        int labeledByRules = 0;
        int labeledByDecision = 0;
        int labeledByFallback = 0;
        int leftUnlabeled = 0;
        int skippedAlreadyProcessed = 0;
        bool mutatedAny = false;

        try
        {
            var mailboxes = await _store.GetMailboxesAsync(account.Id, ct).ConfigureAwait(false);
            var userLabels = UserLabelResolver.ResolveUserLabels(mailboxes);

            // Collect candidate messages for this account (newest first)
            var messages = await LoadAccountMessagesAsync(account.Id, opts, ct).ConfigureAwait(false);
            var me = new UserView(account.Email, account.DisplayName);
            var classifyCountByRule = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var msg in messages)
            {
                ct.ThrowIfCancellationRequested();
                scanned++;

                var currentLabels = msg.Labels.ToList();
                var thread = await _store.GetThreadAsync(msg.ThreadId, ct).ConfigureAwait(false);
                var domain = ExtractDomain(msg.From.Email);
                var intel = string.IsNullOrEmpty(domain) ? null : await _store.GetDomainIntelAsync(domain, ct).ConfigureAwait(false);
                var domainView = intel is not null
                    ? new DomainIntelView(intel.Domain, intel.AgeDays, intel.Registrar, intel.HasMxRecord, intel.HasWebRecord, intel.EspHint)
                    : new DomainIntelView(domain, -1, string.Empty, true, true, string.Empty);

                contactMap.TryGetValue(msg.From.Email, out var contact);
                var senderView = new SenderView(
                    msg.From.Email,
                    msg.From.Name,
                    InContacts: contact is not null,
                    Groups: contact?.Groups ?? [],
                    HasSentReplyTo: (thread?.MessageCount ?? 1) > 1 || contact is not null);

                foreach (var (rule, compiled) in compiledRules)
                {
                    ct.ThrowIfCancellationRequested();

                    var msgView = BuildMessageView(msg, currentLabels);
                    var threadView = thread is not null
                        ? new ThreadView(thread.Id, thread.Subject, thread.MessageCount, thread.UnreadCount, thread.IsStarred, currentLabels)
                        : new ThreadView(msg.ThreadId, msg.Subject, 1, msg.IsRead ? 0 : 1, msg.IsStarred, currentLabels);

                    var matched = true;
                    if (rule.When is not null)
                    {
                        matched = DeclarativeRuleEvaluator.EvaluateCondition(
                            rule.When, msgView, senderView, domainView, now);
                    }

                    var planned = new List<PlannedAction>();
                    if (matched && compiled is not null)
                    {
                        var ctx = new RuleContext
                        {
                            Message = msgView,
                            Thread = threadView,
                            Sender = senderView,
                            Domain = domainView,
                            Calendar = calendarView,
                            Me = me,
                            Now = now
                        };

                        try
                        {
                            matched = compiled.Instance.Execute(ctx, new ScriptBudget());
                            if (ctx.Actions.HasActions)
                                planned.AddRange(ctx.Actions.Actions);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"[rule:{rule.Id}] {ex.Message}");
                            matched = false;
                        }
                    }

                    if (!matched)
                        continue;

                    matchedRulesCount++;
                    foreach (var act in rule.Then)
                        planned.Add(new PlannedAction(act.Type, new Dictionary<string, object?>(act.Params, StringComparer.Ordinal)));

                    foreach (var action in planned)
                    {
                        if (string.Equals(action.Type, "classify_labels", StringComparison.OrdinalIgnoreCase))
                        {
                            var maxPerAccount = GetIntParam(action.Params, "maxPerAccountPerRun", DefaultMaxClassifyPerAccount);
                            var used = classifyCountByRule.GetValueOrDefault(rule.Id, 0);
                            if (used >= maxPerAccount)
                                continue;

                            var onlyExisting = GetBoolParam(action.Params, "onlyExistingUserLabels", true);
                            if (onlyExisting && userLabels.Count == 0)
                                continue;

                            // Never classify a message that already has a user label if onlyUnlabeled (default true).
                            var onlyUnlabeled = GetBoolParam(action.Params, "onlyUnlabeled", true);
                            if (onlyUnlabeled && UserLabelResolver.HasUserLabels(currentLabels))
                                continue;

                            // Skip messages already evaluated by auto-labeler unless reprocessing declined.
                            var existingAnn = await _store.GetAnnotationAsync("message", msg.Id, AutoLabelAnnotationNamespace, ct).ConfigureAwait(false);
                            if (existingAnn is not null && ShouldSkipFromAnnotation(existingAnn, opts.ReprocessPreviouslyDeclined))
                            {
                                skippedAlreadyProcessed++;
                                continue;
                            }

                            classifyCountByRule[rule.Id] = used + 1;
                            var classOpts = BuildClassificationOptions(action.Params);
                            var result = await _classifier.ClassifyAsync(msg, userLabels, classOpts, ct).ConfigureAwait(false);

                            if (result.HasLabel)
                            {
                                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(
                                    AccountId: account.Id,
                                    Kind: MailMutationKind.AddLabel,
                                    MessageIds: [msg.Id],
                                    MailboxId: result.LabelId,
                                    Label: result.LabelName,
                                    ThreadId: msg.ThreadId), ct).ConfigureAwait(false);

                                if (!currentLabels.Contains(result.LabelName!, StringComparer.OrdinalIgnoreCase))
                                    currentLabels.Add(result.LabelName!);
                                mutatedAny = true;

                                if (string.Equals(result.Stage, "decision", StringComparison.OrdinalIgnoreCase))
                                    labeledByDecision++;
                                else
                                    labeledByFallback++;

                                await RecordAutoLabelAnnotationAsync(msg.Id, "labeled", result, now, ct).ConfigureAwait(false);
                            }
                            else if (string.Equals(result.Stage, "none", StringComparison.OrdinalIgnoreCase))
                            {
                                leftUnlabeled++;
                                await RecordAutoLabelAnnotationAsync(msg.Id, "none", result, now, ct).ConfigureAwait(false);
                            }
                            else if (!string.IsNullOrWhiteSpace(result.Error))
                            {
                                var silent = GetBoolParam(action.Params, "silent", true);
                                if (!silent)
                                    errors.Add($"[classify:{msg.Id}] {result.Error}");
                                await LogRuleErrorAsync(account.Id, $"Classification failed for message '{msg.Id}': {result.Error}", rule.Id, ct, "warning").ConfigureAwait(false);
                            }

                            continue;
                        }

                        var applied = await ExecuteStandardActionAsync(
                            account,
                            msg,
                            currentLabels,
                            mailboxes,
                            action,
                            now,
                            ct).ConfigureAwait(false);
                        if (applied.Mutated)
                            mutatedAny = true;
                        if (applied.AddedLabel)
                            labeledByRules++;
                    }
                }
            }

            if (mutatedAny && opts.FlushOutbox)
            {
                try
                {
                    await _syncEngine.FlushOutboxAsync(account.Id, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"Outbox flush warning: {ex.Message}");
                    await LogRuleErrorAsync(account.Id, $"Rule outbox flush failed: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(ex.Message);
            await LogRuleErrorAsync(account.Id, $"Rule execution failed for {account.Email}: {ex.Message}", ex.GetType().Name, ct, "error").ConfigureAwait(false);
        }

        return new AccountRuleExecutionSummary(
            AccountId: account.Id,
            Email: account.Email,
            ScannedMessages: scanned,
            MatchedRuleCount: matchedRulesCount,
            LabeledByRules: labeledByRules,
            LabeledByDecision: labeledByDecision,
            LabeledByFallback: labeledByFallback,
            LeftUnlabeled: leftUnlabeled,
            SkippedAlreadyProcessed: skippedAlreadyProcessed,
            Errors: errors);
    }

    private async Task<(bool Mutated, bool AddedLabel)> ExecuteStandardActionAsync(
        AccountRecord account,
        MessageRecord msg,
        List<string> currentLabels,
        IReadOnlyList<MailboxRecord> mailboxes,
        PlannedAction action,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var type = action.Type.Trim().ToLowerInvariant();
        switch (type)
        {
            case "label":
            {
                var rawLabel = GetStringParam(action.Params, "label");
                if (string.IsNullOrWhiteSpace(rawLabel))
                    return (false, false);

                var onlyExisting = GetBoolParam(action.Params, "onlyExisting", false) ||
                                   GetBoolParam(action.Params, "onlyExistingUserLabels", false);
                var matched = UserLabelResolver.FindMatchingLabel(mailboxes, rawLabel, userLabelsOnly: onlyExisting);
                if (onlyExisting && matched is null)
                    return (false, false);

                var effectiveName = matched?.Name ?? rawLabel.Trim();
                if (currentLabels.Contains(effectiveName, StringComparer.OrdinalIgnoreCase))
                    return (false, false);

                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(
                    AccountId: account.Id,
                    Kind: MailMutationKind.AddLabel,
                    MessageIds: [msg.Id],
                    MailboxId: matched?.Id,
                    Label: effectiveName,
                    ThreadId: msg.ThreadId), ct).ConfigureAwait(false);

                currentLabels.Add(effectiveName);
                await _store.UpsertAnnotationAsync(new AnnotationRecord(
                    EntityType: "message",
                    EntityId: msg.Id,
                    Namespace: AutoLabelAnnotationNamespace,
                    JsonPayload: JsonSerializer.Serialize(new
                    {
                        status = "labeled",
                        label = effectiveName,
                        stage = "rule",
                        evaluatedAt = now.ToString("O", CultureInfo.InvariantCulture)
                    }),
                    UpdatedAt: now), ct).ConfigureAwait(false);
                return (true, true);
            }
            case "remove_label":
            {
                var rawLabel = GetStringParam(action.Params, "label");
                if (string.IsNullOrWhiteSpace(rawLabel))
                    return (false, false);

                var matched = UserLabelResolver.FindMatchingLabel(mailboxes, rawLabel, userLabelsOnly: false);
                var effectiveName = matched?.Name ?? rawLabel.Trim();
                if (!currentLabels.Contains(effectiveName, StringComparer.OrdinalIgnoreCase))
                    return (false, false);

                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(
                    AccountId: account.Id,
                    Kind: MailMutationKind.RemoveLabel,
                    MessageIds: [msg.Id],
                    MailboxId: matched?.Id,
                    Label: effectiveName,
                    ThreadId: msg.ThreadId), ct).ConfigureAwait(false);

                currentLabels.RemoveAll(l => string.Equals(l, effectiveName, StringComparison.OrdinalIgnoreCase));
                return (true, false);
            }
            case "archive":
                if (!UserLabelResolver.IsInInbox(currentLabels))
                    return (false, false);
                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(account.Id, MailMutationKind.Archive, [msg.Id], ThreadId: msg.ThreadId), ct).ConfigureAwait(false);
                currentLabels.RemoveAll(l => string.Equals(l, "inbox", StringComparison.OrdinalIgnoreCase));
                return (true, false);
            case "trash":
                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(account.Id, MailMutationKind.Trash, [msg.Id], ThreadId: msg.ThreadId), ct).ConfigureAwait(false);
                currentLabels.Clear();
                currentLabels.Add("trash");
                return (true, false);
            case "star":
                if (msg.IsStarred) return (false, false);
                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(account.Id, MailMutationKind.Star, [msg.Id], ThreadId: msg.ThreadId), ct).ConfigureAwait(false);
                return (true, false);
            case "mark_read":
                if (msg.IsRead) return (false, false);
                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(account.Id, MailMutationKind.MarkRead, [msg.Id], ThreadId: msg.ThreadId), ct).ConfigureAwait(false);
                return (true, false);
            case "mark_unread":
                if (!msg.IsRead) return (false, false);
                await _syncEngine.EnqueueMutationAsync(new MailMutationRequest(account.Id, MailMutationKind.MarkUnread, [msg.Id], ThreadId: msg.ThreadId), ct).ConfigureAwait(false);
                return (true, false);
            default:
                return (false, false);
        }
    }

    private async Task<List<MessageRecord>> LoadAccountMessagesAsync(
        string accountId,
        RuleExecutionOptions opts,
        CancellationToken ct)
    {
        if (opts.OnlyMessageIds is { Count: > 0 })
        {
            var specific = new List<MessageRecord>(opts.OnlyMessageIds.Count);
            foreach (var mid in opts.OnlyMessageIds)
            {
                var msg = await _store.GetMessageAsync(mid, ct).ConfigureAwait(false);
                if (msg is not null && string.Equals(msg.AccountId, accountId, StringComparison.Ordinal))
                    specific.Add(msg);
            }
            return specific.OrderByDescending(m => m.Date).ToList();
        }

        var threads = await _store.ListThreadsAsync(accountId: accountId, limit: Math.Max(1, opts.MaxThreadsPerAccount), ct: ct).ConfigureAwait(false);
        var messages = new List<MessageRecord>();
        foreach (var th in threads)
        {
            var thMsgs = await _store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
            messages.AddRange(thMsgs.Where(m => string.Equals(m.AccountId, accountId, StringComparison.Ordinal)));
        }
        return messages.OrderByDescending(m => m.Date).ToList();
    }

    private async Task RecordAutoLabelAnnotationAsync(
        string messageId,
        string status,
        EmailLabelClassificationResult result,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            status,
            label = result.LabelName,
            stage = result.Stage,
            confidence = Math.Round(result.Confidence, 4),
            model = result.Model,
            reason = result.Reason,
            candidates = result.TopCandidates.Select(c => new { label = c.Label, probability = Math.Round(c.Probability, 4) }).ToList(),
            evaluatedAt = now.ToString("O", CultureInfo.InvariantCulture)
        });

        await _store.UpsertAnnotationAsync(new AnnotationRecord(
            EntityType: "message",
            EntityId: messageId,
            Namespace: AutoLabelAnnotationNamespace,
            JsonPayload: payload,
            UpdatedAt: now), ct).ConfigureAwait(false);
    }

    private static bool ShouldSkipFromAnnotation(AnnotationRecord ann, bool reprocessPreviouslyDeclined)
    {
        if (string.IsNullOrWhiteSpace(ann.JsonPayload))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(ann.JsonPayload);
            if (!doc.RootElement.TryGetProperty("status", out var statusEl))
                return false;
            var status = statusEl.GetString();
            if (string.Equals(status, "labeled", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(status, "none", StringComparison.OrdinalIgnoreCase))
                return !reprocessPreviouslyDeclined;
        }
        catch (JsonException)
        {
            // Malformed annotation: allow re-evaluation.
        }
        return false;
    }

    private static LabelClassificationOptions BuildClassificationOptions(IReadOnlyDictionary<string, object?> p)
    {
        var model = GetStringParam(p, "decisionModel") ?? GeminiDecisionsClient.DefaultModel;
        var threshold = GetDoubleParam(p, "confidenceThreshold", 0.7);
        var fallback = GetBoolParam(p, "fallbackToChatClient", true);
        var maxChars = GetIntParam(p, "maxInputChars", 2000);
        Dictionary<string, string>? descriptions = null;
        if (p.TryGetValue("labelDescriptions", out var rawDesc) && rawDesc is IDictionary<object, object> objDict)
        {
            descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in objDict)
            {
                var k = kv.Key?.ToString();
                var v = kv.Value?.ToString();
                if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                    descriptions[k.Trim()] = v.Trim();
            }
        }
        else if (rawDesc is IReadOnlyDictionary<string, object?> strDict)
        {
            descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in strDict)
            {
                var v = kv.Value?.ToString();
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(v))
                    descriptions[kv.Key.Trim()] = v.Trim();
            }
        }

        return new LabelClassificationOptions(model, threshold, fallback, maxChars, descriptions);
    }

    private static MessageView BuildMessageView(MessageRecord m, IReadOnlyList<string> labels) =>
        new(
            m.Id,
            m.ThreadId,
            m.Subject,
            m.BodyText,
            m.Snippet,
            new EmailAddressView(m.From.Name, m.From.Email),
            m.To.Select(x => new EmailAddressView(x.Name, x.Email)).ToList(),
            m.Cc.Select(x => new EmailAddressView(x.Name, x.Email)).ToList(),
            m.Date,
            m.IsRead,
            m.IsStarred,
            m.HasListUnsubscribe,
            m.AuthResults,
            labels,
            m.Attachments.Select(a => new AttachmentView(a.Filename, a.MimeType, a.SizeBytes)).ToList(),
            m.LinkHosts,
            m.LocalScamScore);

    private static string? GetStringParam(IReadOnlyDictionary<string, object?> p, string key) =>
        p.TryGetValue(key, out var val) && val is not null ? Convert.ToString(val, CultureInfo.InvariantCulture)?.Trim() : null;

    private static bool GetBoolParam(IReadOnlyDictionary<string, object?> p, string key, bool fallback)
    {
        if (!p.TryGetValue(key, out var val) || val is null)
            return fallback;
        if (val is bool b)
            return b;
        return bool.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), out var parsed) ? parsed : fallback;
    }

    private static int GetIntParam(IReadOnlyDictionary<string, object?> p, string key, int fallback)
    {
        if (!p.TryGetValue(key, out var val) || val is null)
            return fallback;
        if (val is int i)
            return i;
        return int.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static double GetDoubleParam(IReadOnlyDictionary<string, object?> p, string key, double fallback)
    {
        if (!p.TryGetValue(key, out var val) || val is null)
            return fallback;
        if (val is double d)
            return d;
        if (val is float f)
            return f;
        if (val is decimal m)
            return (double)m;
        return double.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static string ExtractDomain(string email)
    {
        var at = email.LastIndexOf('@');
        return at >= 0 && at + 1 < email.Length ? email[(at + 1)..].Trim().ToLowerInvariant() : string.Empty;
    }

    private async Task LogRuleErrorAsync(string accountId, string message, string? detail, CancellationToken ct, string severity)
    {
        try
        {
            await _store.AddErrorLogAsync(new ErrorLogEntry(
                Id: 0,
                Scope: "rules",
                Message: message,
                Detail: detail,
                CreatedAt: _time.GetUtcNow(),
                AccountId: accountId,
                Severity: severity), ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore secondary error-log write failures.
        }
    }

    public void Dispose() => _runGate.Dispose();
}
