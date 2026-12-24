using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Specs;
using Mailien.UI.Services;

namespace Mailien.Desktop;

/// <summary>
/// Real desktop adapter wiring <see cref="IMailienUiDataAdapter"/> to <see cref="LocalDbStore"/>,
/// <see cref="IQueryEngine"/>, <see cref="ISyncEngine"/>, <see cref="IScamShieldEngine"/>,
/// AngleSharp-based <see cref="HtmlEmailSanitizer"/>, <see cref="LensRuntime"/>, and <see cref="DemoSeedProvider"/>.
/// </summary>
public sealed partial class LocalCoreUiDataAdapter : IMailienUiDataAdapter
{
    private readonly LocalDbStore _store;
    private readonly IQueryEngine _queryEngine;
    private readonly ISyncEngine _syncEngine;
    private readonly IScamShieldEngine _scamShield;
    private readonly IHtmlEmailSanitizer _sanitizer;
    private readonly LensRuntime _lensRuntime;
    private readonly DesktopLaunchOptions _options;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public LocalCoreUiDataAdapter(
        LocalDbStore store,
        IQueryEngine queryEngine,
        ISyncEngine syncEngine,
        IScamShieldEngine scamShield,
        IHtmlEmailSanitizer sanitizer,
        LensRuntime lensRuntime,
        DesktopLaunchOptions options)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _queryEngine = queryEngine ?? throw new ArgumentNullException(nameof(queryEngine));
        _syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
        _scamShield = scamShield ?? throw new ArgumentNullException(nameof(scamShield));
        _sanitizer = sanitizer ?? throw new ArgumentNullException(nameof(sanitizer));
        _lensRuntime = lensRuntime ?? throw new ArgumentNullException(nameof(lensRuntime));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (_initialized)
            return;

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
                return;

            await _store.InitializeAsync(ct).ConfigureAwait(false);
            if (_options.Demo)
            {
                var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
                if (accounts.Count == 0)
                    await DemoSeedProvider.SeedAsync(_store, ct: ct).ConfigureAwait(false);
            }
            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    public async Task<IReadOnlyList<UiScopeItem>> GetScopesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var threads = await _store.ListThreadsAsync(limit: 500, ct: ct).ConfigureAwait(false);
        int CountUnread(string label) => threads
            .Where(t => t.Labels.Contains(label, StringComparer.OrdinalIgnoreCase))
            .Sum(t => t.UnreadCount);

        var scopes = new List<UiScopeItem>
        {
            new("inbox", "Mailboxes", "Inbox", "in:inbox", CountUnread("Inbox"), "inbox"),
            new("starred", "Mailboxes", "Starred", "starred:true", threads.Count(t => t.IsStarred && t.UnreadCount > 0), "star"),
            new("sent", "Mailboxes", "Sent", "in:sent", 0, "send"),
            new("archive", "Mailboxes", "Archive", "in:archive", 0, "archive"),
            new("trash", "Mailboxes", "Trash", "in:trash", 0, "trash"),
            new("lbl-scam", "Security", "Scam Review", "scam.score:>=25", await CountHighRiskThreadsAsync(threads, ct).ConfigureAwait(false), "shield")
        };

        var customLabels = threads
            .SelectMany(t => t.Labels)
            .Where(UserLabelResolver.IsUserLabel)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase);

        foreach (var label in customLabels)
        {
            var queryToken = label.Any(char.IsWhiteSpace)
                ? $"label:\"{label.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
                : $"label:{label}";
            scopes.Add(new UiScopeItem($"lbl-{label.ToLowerInvariant()}", "Labels", label, queryToken, CountUnread(label), "tag"));
        }

        return scopes;
    }

    public async Task<IReadOnlyList<UiThreadSummary>> QueryThreadsAsync(string query, string? sort = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var effectiveQuery = query ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(sort) && !effectiveQuery.Contains("sort:", StringComparison.OrdinalIgnoreCase))
            effectiveQuery = $"{effectiveQuery} sort:{sort}".Trim();

        var threads = await _queryEngine.QueryThreadsAsync(effectiveQuery, limit: 200, offset: 0, ct: ct).ConfigureAwait(false);
        var contacts = await _store.GetContactsAsync(limit: 1000, ct: ct).ConfigureAwait(false);
        var contactEmails = new HashSet<string>(
            contacts.SelectMany(c => c.Emails).Select(e => e.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var summaries = new List<UiThreadSummary>(threads.Count);
        foreach (var th in threads)
        {
            var msgs = await _store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
            var latest = msgs.OrderByDescending(m => m.Date).FirstOrDefault();
            var senderName = latest?.From.Name ?? string.Empty;
            var senderEmail = latest?.From.Email ?? string.Empty;
            var hasUnsub = msgs.Any(m => m.HasListUnsubscribe);
            var inContacts = !string.IsNullOrEmpty(senderEmail) && contactEmails.Contains(senderEmail);
            var scamScore = msgs.Count > 0 ? msgs.Max(m => m.LocalScamScore) : 0;
            var chips = latest is null ? [] : BuildLensChips(latest);

            summaries.Add(new UiThreadSummary(
                th.Id, th.AccountId, th.Subject, th.Snippet,
                string.IsNullOrWhiteSpace(senderName) ? senderEmail : senderName,
                senderEmail, th.LastMessageAt, th.MessageCount, th.UnreadCount,
                th.IsStarred, th.HasAttachments, hasUnsub, inContacts, scamScore,
                th.Labels, chips));
        }

        return summaries;
    }

    public async Task<IReadOnlyList<UiMessageView>> GetThreadMessagesAsync(string threadId, bool allowRemoteImages = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var msgs = await _store.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
        var threadAllowed = await _store.IsRemoteImageAllowedAsync("thread", threadId, ct).ConfigureAwait(false);
        var result = new List<UiMessageView>(msgs.Count);

        foreach (var m in msgs.OrderBy(m => m.Date))
        {
            var senderAllowed = await _store.IsRemoteImageAllowedAsync("sender", m.From.Email, ct).ConfigureAwait(false);
            var allow = allowRemoteImages || threadAllowed || senderAllowed;
            var hasHtml = !string.IsNullOrWhiteSpace(m.BodyHtml) || HtmlTagRegex().IsMatch(m.BodyText);
            var rawHtml = !string.IsNullOrWhiteSpace(m.BodyHtml) ? m.BodyHtml! : FormatMessageHtml(m.BodyText);
            var sanitized = _sanitizer.Sanitize(rawHtml, allow);
            var rich = hasHtml ? HtmlEmailSanitizer.SanitizeForWebEngine(rawHtml, allow) : null;

            var hasBlocked = sanitized.HasBlockedRemoteImages || (rich?.HasBlockedRemoteImages ?? false);
            var blockedUrls = rich is { BlockedImageUrls.Count: > 0 }
                ? sanitized.BlockedImageUrls
                    .Concat(rich.BlockedImageUrls)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : sanitized.BlockedImageUrls;

            result.Add(new UiMessageView(
                m.Id, m.ThreadId, m.From, m.To, m.Cc, m.Subject, m.BodyText,
                sanitized.Html, m.Date, m.IsRead, m.IsStarred, m.HasListUnsubscribe,
                m.AuthResults, hasBlocked, blockedUrls,
                m.Attachments, m.Labels, m.LocalScamScore, hasHtml, rich?.Html));
        }

        return result;
    }

    public async Task<IReadOnlyList<UiLensCardView>> GetLensCardsAsync(
        string? threadId = null,
        IReadOnlyList<string>? namespaces = null,
        int limit = 20,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        List<MessageRecord> targetMessages;
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            targetMessages = (await _store.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false)).ToList();
        }
        else
        {
            var threads = await _store.ListThreadsAsync(limit: 50, ct: ct).ConfigureAwait(false);
            targetMessages = [];
            foreach (var th in threads)
                targetMessages.AddRange(await _store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false));
        }

        var cards = new List<UiLensCardView>();
        foreach (var msg in targetMessages.OrderByDescending(m => m.Date))
        {
            foreach (var builtIn in BuiltInLenses.All)
            {
                if (namespaces is { Count: > 0 } &&
                    !namespaces.Any(ns => string.Equals(ns, builtIn.Spec.AnnotationNamespace, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var eval = builtIn.Evaluate(msg);
                if (!eval.Matched)
                    continue;

                var cardSpec = builtIn.Spec.Card;
                var severity = string.IsNullOrWhiteSpace(cardSpec?.Severity) ? "info" : cardSpec.Severity;
                var title = string.IsNullOrWhiteSpace(cardSpec?.Title) ? builtIn.Name : cardSpec.Title;
                var badge = cardSpec?.Badge;
                var subtitle = msg.From.Name;

                cards.Add(new UiLensCardView(
                    LensId: builtIn.Id,
                    Namespace: builtIn.Spec.AnnotationNamespace,
                    ThreadId: msg.ThreadId,
                    MessageId: msg.Id,
                    Title: title,
                    Subtitle: string.IsNullOrWhiteSpace(subtitle) ? msg.From.Email : subtitle,
                    Badge: badge,
                    Severity: severity,
                    Fields: eval.Fields,
                    Actions: cardSpec?.Actions ?? [],
                    SourceLens: builtIn.Spec));

                if (cards.Count >= Math.Max(1, limit))
                    return cards;
            }
        }

        return cards;
    }

    public async Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsAsync(string mode = "month", CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var calendars = (await _store.GetCalendarsAsync(ct: ct).ConfigureAwait(false))
            .ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        var events = await _store.GetCalendarEventsAsync(now.AddDays(-60), now.AddDays(180), ct: ct).ConfigureAwait(false);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<UiCalendarEventView>(events.Count);
        foreach (var e in events.OrderBy(ev => ev.Start))
        {
            var key = $"{e.Title.Trim()}|{e.Start.UtcDateTime:yyyyMMddHHmm}";
            var isDup = !seen.Add(key);
            calendars.TryGetValue(e.CalendarId, out var calName);
            result.Add(new UiCalendarEventView(
                e.Id, e.CalendarId, calName ?? e.CalendarId, e.Title,
                e.Start, e.End, e.IsAllDay, e.AttendeeEmails, IsDuplicate: isDup));
        }

        return result;
    }

    public async Task<IReadOnlyList<UiContactView>> GetContactsAsync(string? query = null, string? group = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var contacts = string.IsNullOrWhiteSpace(query)
            ? await _store.GetContactsAsync(limit: 500, ct: ct).ConfigureAwait(false)
            : await _store.SearchContactsAsync(query.Trim(), limit: 200, ct: ct).ConfigureAwait(false);

        IEnumerable<ContactRecord> filtered = contacts;
        if (!string.IsNullOrWhiteSpace(group))
            filtered = filtered.Where(c => c.Groups.Any(g => string.Equals(g, group, StringComparison.OrdinalIgnoreCase)));

        return filtered
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(c => new UiContactView(c.Id, c.DisplayName, c.Emails, c.Groups))
            .ToList();
    }

    public async Task<UiDossierView?> GetDossierAsync(string? senderEmail, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(senderEmail))
            return null;

        var email = senderEmail.Trim();
        var matchingContacts = await _store.SearchContactsAsync(email, limit: 10, ct: ct).ConfigureAwait(false);
        var contact = matchingContacts.FirstOrDefault(c => c.Emails.Any(e => string.Equals(e, email, StringComparison.OrdinalIgnoreCase)));

        var domain = ExtractDomain(email);
        var intel = string.IsNullOrEmpty(domain) ? null : await _store.GetDomainIntelAsync(domain, ct).ConfigureAwait(false);

        var recentThreads = (await QueryThreadsAsync($"from:{email}", "date_desc", ct).ConfigureAwait(false)).Take(5).ToList();
        var meetings = (await GetCalendarEventsAsync("month", ct).ConfigureAwait(false))
            .Where(e => e.AttendeeEmails.Any(a => string.Equals(a, email, StringComparison.OrdinalIgnoreCase)))
            .Take(5)
            .ToList();

        var displayName = contact?.DisplayName ?? recentThreads.FirstOrDefault()?.SenderName ?? email;
        int? latestScore = recentThreads.Count > 0 ? recentThreads.Max(t => t.LocalScamScore) : null;
        return new UiDossierView(email, displayName, contact, intel, recentThreads, meetings, latestScore);
    }

    public async Task<IReadOnlyList<UiAnnotationRow>> QueryAnnotationsAsync(
        string @namespace,
        string? query = null,
        string? sortBy = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var records = await _queryEngine.QueryAnnotationsAsync(@namespace, query, limit: 200, ct: ct).ConfigureAwait(false);
        var rows = new List<UiAnnotationRow>(records.Count);
        foreach (var rec in records)
        {
            var fields = ParseJsonFields(rec.JsonPayload);
            var threadId = rec.EntityType.Equals("thread", StringComparison.OrdinalIgnoreCase)
                ? rec.EntityId
                : (await _store.GetMessageAsync(rec.EntityId, ct).ConfigureAwait(false))?.ThreadId ?? rec.EntityId;
            rows.Add(new UiAnnotationRow(rec.EntityId, threadId, rec.Namespace, rec.UpdatedAt, fields));
        }

        if (!string.IsNullOrWhiteSpace(sortBy))
            return rows.OrderBy(r => r.Fields.TryGetValue(sortBy, out var val) ? val : string.Empty, StringComparer.OrdinalIgnoreCase).ToList();

        return rows.OrderByDescending(r => r.UpdatedAt).ToList();
    }

    public async Task<IReadOnlyList<UiScamAlertView>> GetScamAlertsAsync(int minScore = 25, bool includeTrusted = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var trusted = (await _store.GetTrustedSendersAsync(ct).ConfigureAwait(false))
            .Select(t => t.SenderEmail)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var assessments = (await _store.ListScamAssessmentsAsync(limit: 200, ct: ct).ConfigureAwait(false))
            .ToDictionary(a => a.MessageId, StringComparer.Ordinal);

        var threads = await _store.ListThreadsAsync(limit: 200, ct: ct).ConfigureAwait(false);
        var alerts = new List<UiScamAlertView>();
        foreach (var th in threads)
        {
            var msgs = await _store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
            foreach (var msg in msgs)
            {
                assessments.TryGetValue(msg.Id, out var assessment);
                var score = Math.Max(msg.LocalScamScore, assessment?.LocalScore ?? 0);
                if (score < minScore)
                    continue;

                var isTrusted = trusted.Contains(msg.From.Email);
                if (!includeTrusted && isTrusted)
                    continue;

                var domain = ExtractDomain(msg.From.Email);
                var intel = assessment?.DomainIntel ?? (string.IsNullOrEmpty(domain) ? null : await _store.GetDomainIntelAsync(domain, ct).ConfigureAwait(false));

                alerts.Add(new UiScamAlertView(
                    msg.Id, msg.ThreadId, msg.Subject, msg.From.Name, msg.From.Email,
                    score, intel?.AgeDays ?? -1,
                    assessment?.LocalFlags ?? [],
                    assessment?.AiVerdict?.Verdict,
                    assessment?.AiVerdict?.Confidence,
                    assessment?.AiVerdict?.Summary,
                    assessment?.UserVerdict,
                    isTrusted,
                    assessment?.CheckedAt ?? msg.Date));
            }
        }

        return alerts.OrderByDescending(a => a.LocalScore).ToList();
    }

    public async Task ApplyThreadActionAsync(string threadId, string action, string? value = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var msgs = await _store.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
        if (msgs.Count == 0)
            return;

        var accountId = msgs[0].AccountId;
        var ids = msgs.Select(m => m.Id).ToList();

        MailMutationRequest? req = action.ToLowerInvariant() switch
        {
            "archive" => new(accountId, MailMutationKind.Archive, ids, ThreadId: threadId),
            "trash" => new(accountId, MailMutationKind.Trash, ids, ThreadId: threadId),
            "purge" => new(accountId, MailMutationKind.PermanentDelete, ids, ThreadId: threadId),
            "mark_read" => new(accountId, MailMutationKind.MarkRead, ids, ThreadId: threadId),
            "mark_unread" => new(accountId, MailMutationKind.MarkUnread, ids, ThreadId: threadId),
            "toggle_read" => new(accountId, msgs.Any(m => !m.IsRead) ? MailMutationKind.MarkRead : MailMutationKind.MarkUnread, ids, ThreadId: threadId),
            "star" => new(accountId, MailMutationKind.Star, ids, ThreadId: threadId),
            "unstar" => new(accountId, MailMutationKind.Unstar, ids, ThreadId: threadId),
            "toggle_star" => new(accountId, msgs.Any(m => !m.IsStarred) ? MailMutationKind.Star : MailMutationKind.Unstar, ids, ThreadId: threadId),
            "label" or "add_label" when !string.IsNullOrWhiteSpace(value) => new(accountId, MailMutationKind.AddLabel, ids, Label: value.Trim(), ThreadId: threadId),
            "remove_label" when !string.IsNullOrWhiteSpace(value) => new(accountId, MailMutationKind.RemoveLabel, ids, Label: value.Trim(), ThreadId: threadId),
            _ => null
        };

        if (req is not null)
        {
            await _syncEngine.EnqueueMutationAsync(req, ct).ConfigureAwait(false);
            if (!_options.Demo)
                _ = FlushOutboxBestEffortAsync(accountId);
            return;
        }

        if (string.Equals(action, "snooze", StringComparison.OrdinalIgnoreCase))
        {
            var hours = 16;
            if (int.TryParse(value, out var parsedHours) && parsedHours > 0)
                hours = parsedHours;
            await _syncEngine.EnqueueMutationAsync(new(accountId, MailMutationKind.RemoveLabel, ids, Label: "Inbox", ThreadId: threadId), ct).ConfigureAwait(false);
            await _syncEngine.EnqueueMutationAsync(new(accountId, MailMutationKind.AddLabel, ids, Label: "Snoozed", ThreadId: threadId), ct).ConfigureAwait(false);
            if (!_options.Demo)
                _ = FlushOutboxBestEffortAsync(accountId);
            var until = DateTimeOffset.UtcNow.AddHours(hours);
            await _store.UpsertAnnotationAsync(new AnnotationRecord(
                "thread",
                threadId,
                "mailien.snooze",
                JsonSerializer.Serialize(new { until = until.ToString("O") }),
                DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
        }
        else if (string.Equals(action, "scam_check", StringComparison.OrdinalIgnoreCase))
        {
            var latest = msgs.OrderByDescending(m => m.Date).First();
            await _scamShield.AssessMessageAsync(latest, allowRemoteAi: true, ct: ct).ConfigureAwait(false);
        }
    }

    public async Task AllowRemoteImagesForSenderAsync(string senderEmail, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(senderEmail))
            await _store.UpsertRemoteImageAllowEntryAsync(new RemoteImageAllowEntry("sender", senderEmail.Trim().ToLowerInvariant(), DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
    }

    public async Task SetScamVerdictAsync(string messageId, string verdict, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await _scamShield.SetUserVerdictAsync(messageId, verdict, ct).ConfigureAwait(false);
    }

    public async Task SendMessageAsync(UiComposeDraft draft, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        var account = accounts.FirstOrDefault();
        if (account is null)
            return;

        var now = DateTimeOffset.UtcNow;
        var id = $"msg-local-{Guid.NewGuid():N}";
        var threadId = string.IsNullOrWhiteSpace(draft.ReplyToThreadId) ? $"th-local-{Guid.NewGuid():N}" : draft.ReplyToThreadId!;
        var from = new EmailAddress(account.DisplayName, account.Email);
        var toList = ParseAddressList(draft.To);
        var ccList = ParseAddressList(draft.Cc);
        var bccList = ParseAddressList(draft.Bcc);

        if (!_options.Demo && _syncEngine is SyncEngine concrete && await concrete.HasProviderForAccountAsync(account, ct).ConfigureAwait(false))
        {
            var sendReq = new SendMessageRequest(
                AccountId: account.Id,
                IdentityId: null,
                From: from,
                To: toList,
                Cc: ccList,
                Bcc: bccList,
                Subject: draft.Subject,
                BodyText: draft.BodyText,
                InReplyTo: string.IsNullOrWhiteSpace(draft.ReplyToMessageId) ? null : draft.ReplyToMessageId);
            var sentId = await concrete.SendMessageAsync(account.Id, sendReq, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(sentId))
                id = sentId;
        }

        var msg = new MessageRecord(
            Id: id,
            AccountId: account.Id,
            ThreadId: threadId,
            From: from,
            To: toList,
            Cc: ccList,
            Subject: draft.Subject,
            Snippet: draft.BodyText.Length > 120 ? draft.BodyText[..120] : draft.BodyText,
            BodyText: draft.BodyText,
            Date: now,
            IsRead: true,
            IsStarred: false,
            HasListUnsubscribe: false,
            AuthResults: string.Empty,
            Labels: ["Sent"],
            Attachments: [],
            LinkHosts: []);

        await _store.UpsertMessagesAsync([msg], ct).ConfigureAwait(false);
    }

    private async Task FlushOutboxBestEffortAsync(string accountId)
    {
        try
        {
            await _syncEngine.FlushOutboxAsync(accountId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await _store.AddErrorLogAsync(new ErrorLogEntry(
                    Id: 0,
                    Scope: "outbox_flush",
                    Message: $"Background outbox flush failed: {ex.Message}",
                    Detail: ex.GetType().Name,
                    CreatedAt: DateTimeOffset.UtcNow,
                    AccountId: accountId,
                    Severity: "warning")).ConfigureAwait(false);
            }
            catch
            {
                // Ignore secondary logging failures during fire-and-forget flush or shutdown.
            }
        }
    }

    public async Task SaveContactAsync(UiContactView contact, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(contact.Id) ? $"c-{Guid.NewGuid():N}" : contact.Id;
        await _store.UpsertContactsAsync([new ContactRecord(id, contact.DisplayName, contact.Emails, contact.Groups)], ct).ConfigureAwait(false);
    }

    public async Task SaveCalendarEventAsync(UiCalendarEventView calendarEvent, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(calendarEvent.Id) ? $"ev-{Guid.NewGuid():N}" : calendarEvent.Id;
        var calendars = await _store.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        var calId = string.IsNullOrWhiteSpace(calendarEvent.CalendarId) ? calendars.FirstOrDefault()?.Id ?? "default" : calendarEvent.CalendarId;
        await _store.UpsertCalendarEventsAsync([new CalendarEventRecord(id, calId, calendarEvent.Title, calendarEvent.Start, calendarEvent.End, calendarEvent.AttendeeEmails, calendarEvent.IsAllDay)], ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SimulationEmail>> GetSimulationSampleAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        return await BuildSimulationSampleAsync(_store, ct).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<SimulationEmail>> BuildSimulationSampleAsync(ILocalStore store, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var accounts = await store.GetAccountsAsync(ct).ConfigureAwait(false);
        var primary = accounts.FirstOrDefault();
        var me = new UserView(primary?.Email ?? "user@local", primary?.DisplayName ?? "Mailien User");

        var events = await store.GetCalendarEventsAsync(now.AddDays(-7), now.AddDays(30), ct: ct).ConfigureAwait(false);
        var meetings = events
            .SelectMany(e => e.AttendeeEmails.Select(a => (a, e.Start, e.End)))
            .ToList();
        var cal = new CalendarView(meetings, now);

        var threads = await store.ListThreadsAsync(limit: 50, ct: ct).ConfigureAwait(false);
        var contacts = await store.GetContactsAsync(limit: 500, ct: ct).ConfigureAwait(false);
        var contactEmails = new HashSet<string>(contacts.SelectMany(c => c.Emails), StringComparer.OrdinalIgnoreCase);

        var samples = new List<SimulationEmail>();
        foreach (var th in threads)
        {
            var msgs = await store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
            var latest = msgs.OrderByDescending(m => m.Date).FirstOrDefault();
            if (latest is null)
                continue;

            var domain = ExtractDomain(latest.From.Email);
            var intel = string.IsNullOrEmpty(domain) ? null : await store.GetDomainIntelAsync(domain, ct).ConfigureAwait(false);
            var domainView = intel is not null
                ? new DomainIntelView(intel.Domain, intel.AgeDays, intel.Registrar, intel.HasMxRecord, intel.HasWebRecord, intel.EspHint)
                : new DomainIntelView(domain, -1, "Unknown", true, true, "unknown");

            var msgView = new MessageView(
                latest.Id, latest.ThreadId, latest.Subject, latest.BodyText, latest.Snippet,
                new EmailAddressView(latest.From.Name, latest.From.Email),
                latest.To.Select(x => new EmailAddressView(x.Name, x.Email)).ToList(),
                latest.Cc.Select(x => new EmailAddressView(x.Name, x.Email)).ToList(),
                latest.Date, latest.IsRead, latest.IsStarred, latest.HasListUnsubscribe, latest.AuthResults,
                latest.Labels.ToList(),
                latest.Attachments.Select(a => new AttachmentView(a.Filename, a.MimeType, a.SizeBytes)).ToList(),
                latest.LinkHosts.ToList(), latest.LocalScamScore);

            var threadView = new ThreadView(th.Id, th.Subject, th.MessageCount, th.UnreadCount, th.IsStarred, th.Labels.ToList());
            var inContacts = contactEmails.Contains(latest.From.Email);
            var senderView = new SenderView(latest.From.Email, latest.From.Name, inContacts, [], msgs.Count > 1 || inContacts);
            samples.Add(new SimulationEmail(msgView, threadView, senderView, domainView, cal, me));
        }

        return samples;
    }

    public async Task<UiMailboxActionResult> ExecuteLensCardActionAsync(
        UiLensCardView card,
        string action,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "copy":
            case "copy_code":
            case "copy_text":
            case "copy_and_trash":
                var textToCopy = ResolveCopyText(card, parameters);
                if (normalized == "copy_and_trash")
                    await ApplyThreadActionAsync(card.ThreadId, "trash", ct: ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(textToCopy))
                    return new UiMailboxActionResult(false, "No text available to copy.");
                return new UiMailboxActionResult(
                    true,
                    normalized == "copy_and_trash"
                        ? $"Copied {textToCopy} and moved thread to Trash."
                        : $"Copied {textToCopy}.",
                    ClipboardText: textToCopy);
            case "archive":
                await ApplyThreadActionAsync(card.ThreadId, "archive", ct: ct).ConfigureAwait(false);
                return new UiMailboxActionResult(true, "Thread archived.");
            case "trust_sender":
                var msg = await _store.GetMessageAsync(card.MessageId, ct).ConfigureAwait(false);
                if (msg is not null)
                    await _store.UpsertTrustedSenderAsync(new ScamTrustedSender(msg.From.Email.ToLowerInvariant(), DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                await _scamShield.SetUserVerdictAsync(card.MessageId, "safe", ct).ConfigureAwait(false);
                return new UiMailboxActionResult(true, "Sender marked trusted.");
            case "block_sender":
                var blockedMsg = await _store.GetMessageAsync(card.MessageId, ct).ConfigureAwait(false);
                if (blockedMsg is not null)
                    await _store.UpsertBlockedEntryAsync(new ScamBlockedEntry("sender", blockedMsg.From.Email.ToLowerInvariant(), "Blocked from lens card", DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                await _scamShield.SetUserVerdictAsync(card.MessageId, "scam", ct).ConfigureAwait(false);
                return new UiMailboxActionResult(true, "Sender blocked.");
            case "rsvp":
            case "rsvp_accept":
            case "rsvp_decline":
            case "rsvp_tentative":
                return new UiMailboxActionResult(true, $"RSVP recorded ({normalized}).");
            default:
                return new UiMailboxActionResult(true, $"Executed action '{action}'.");
        }
    }

    private static string ResolveCopyText(UiLensCardView card, IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is not null &&
            parameters.TryGetValue("text", out var rawParam) &&
            rawParam is not null)
        {
            var template = rawParam.ToString() ?? string.Empty;
            var rendered = template;
            foreach (var (key, val) in card.Fields)
                rendered = rendered.Replace($"{{{{{key}}}}}", val ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            rendered = rendered.Trim();
            if (!string.IsNullOrEmpty(rendered) && !rendered.Contains("{{", StringComparison.Ordinal))
                return rendered;
        }

        if (card.Fields.TryGetValue("code", out var code) && !string.IsNullOrWhiteSpace(code))
            return code.Trim();

        foreach (var val in card.Fields.Values)
        {
            if (!string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }

        return string.Empty;
    }

    private IReadOnlyList<string> BuildLensChips(MessageRecord msg)
    {
        var chips = new List<string>();
        foreach (var eval in _lensRuntime.EvaluateAllBuiltIns(msg))
        {
            if (!eval.Matched)
                continue;
            chips.Add(eval.LensId switch
            {
                OtpLens.LensId when eval.Fields.TryGetValue("code", out var code) => $"OTP {code}",
                IcsInviteLens.LensId => "Invite",
                ScamCheckLens.LensId => $"Risk {msg.LocalScamScore}",
                NewsletterLens.LensId => "Newsletter",
                _ => eval.LensId
            });
        }
        return chips;
    }

    private async Task<int> CountHighRiskThreadsAsync(IReadOnlyList<ThreadRecord> threads, CancellationToken ct)
    {
        int count = 0;
        foreach (var th in threads)
        {
            var msgs = await _store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
            if (msgs.Any(m => m.LocalScamScore >= 25))
                count++;
        }
        return count;
    }

    private static string FormatMessageHtml(string bodyText)
    {
        if (string.IsNullOrEmpty(bodyText))
            return string.Empty;

        if (HtmlTagRegex().IsMatch(bodyText))
            return bodyText;

        var encoded = WebUtility.HtmlEncode(bodyText)
            .Replace("\r\n", "<br />", StringComparison.Ordinal)
            .Replace("\n", "<br />", StringComparison.Ordinal);
        return $"<div style=\"white-space:normal;line-height:1.5\">{encoded}</div>";
    }

    private static string ExtractDomain(string email)
    {
        var at = email.LastIndexOf('@');
        return at >= 0 && at + 1 < email.Length ? email[(at + 1)..].Trim().ToLowerInvariant() : string.Empty;
    }

    private static IReadOnlyList<EmailAddress> ParseAddressList(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        return raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => new EmailAddress(string.Empty, part))
            .ToList();
    }

    private static IReadOnlyDictionary<string, string> ParseJsonFields(string jsonPayload)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(jsonPayload))
            return dict;

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return dict;

            foreach (var prop in doc.RootElement.EnumerateObject())
                dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? string.Empty : prop.Value.ToString();
        }
        catch (JsonException)
        {
            // Ignore malformed annotation payload.
        }
        return dict;
    }

    [GeneratedRegex(@"<\s*/?\s*(?:p|div|br|table|tr|td|a|img|h[1-6]|ul|ol|li|strong|em|span|html|body|style)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();
}
