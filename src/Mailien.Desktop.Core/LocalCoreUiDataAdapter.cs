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
                m.Attachments, m.Labels, m.LocalScamScore, hasHtml, rich?.Html,
                AccountId: m.AccountId));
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

    public async Task<IReadOnlyList<UiCalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var accounts = (await _store.GetAccountsAsync(ct).ConfigureAwait(false))
            .ToDictionary(a => a.Id, a => a.Email, StringComparer.Ordinal);
        var calendars = await _store.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        return calendars
            .Select(c => new UiCalendarInfo(
                Id: c.Id,
                AccountId: c.AccountId,
                AccountEmail: accounts.TryGetValue(c.AccountId, out var email) ? email : string.Empty,
                Name: c.Name,
                Color: CalendarViewHelper.SafeColor(c.Color),
                IsDefault: c.IsDefault,
                IsReadOnly: c.IsReadOnly,
                IsVisible: c.IsVisible))
            .OrderByDescending(c => c.IsDefault)
            .ThenBy(c => c.AccountEmail, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task SetCalendarVisibleAsync(string calendarId, bool isVisible, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(calendarId))
            return;
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var calendars = await _store.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        var target = calendars.FirstOrDefault(c => string.Equals(c.Id, calendarId, StringComparison.Ordinal));
        if (target is null || target.IsVisible == isVisible)
            return;
        await _store.UpsertCalendarAsync(target with { IsVisible = isVisible }, ct).ConfigureAwait(false);
    }

    public async Task<bool> GetCalendarDeduplicateAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var raw = await _store.GetSettingAsync(CalendarViewHelper.SettingDeduplicateEvents, ct).ConfigureAwait(false);
        return string.Equals(raw?.Trim(), "1", StringComparison.Ordinal)
               || string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task SetCalendarDeduplicateAsync(bool enabled, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await _store.SetSettingAsync(CalendarViewHelper.SettingDeduplicateEvents, enabled ? "1" : "0", ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsAsync(string mode = "month", CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await GetCalendarEventsInRangeAsync(
            now.AddDays(-60),
            now.AddDays(180),
            includeHiddenCalendars: false,
            deduplicate: false,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsInRangeAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeHiddenCalendars = false,
        bool deduplicate = false,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var calInfos = await GetCalendarsAsync(ct).ConfigureAwait(false);
        var calById = calInfos.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var events = await _store.GetCalendarEventsAsync(start, end, ct: ct).ConfigureAwait(false);

        var mapped = new List<UiCalendarEventView>(events.Count);
        foreach (var e in events)
        {
            var hasCal = calById.TryGetValue(e.CalendarId, out var cal);
            if (!includeHiddenCalendars && hasCal && !cal!.IsVisible)
                continue;

            var calName = cal?.Name ?? e.CalendarId;
            var calColor = cal?.Color ?? CalendarViewHelper.SafeColor(null);
            var isReadOnly = cal?.IsReadOnly ?? false;
            var isRecurring = !string.IsNullOrWhiteSpace(e.RRule);

            if (isRecurring)
            {
                var ical = new IcalEventData(
                    Uid: e.Id,
                    CalendarId: e.CalendarId,
                    Title: e.Title,
                    Start: e.Start,
                    End: e.End,
                    IsAllDay: e.IsAllDay,
                    Description: e.Description,
                    Location: e.Location,
                    RRule: e.RRule,
                    Attendees: e.AttendeeEmails.Select(em => new IcalAttendee(em)).ToList());

                var expanded = IcalCodec.ExpandRecurrence(ical, start, end, maxOccurrences: 250);
                foreach (var occ in expanded)
                {
                    mapped.Add(new UiCalendarEventView(
                        Id: occ.Id,
                        CalendarId: occ.CalendarId,
                        CalendarName: calName,
                        Title: occ.Title,
                        Start: occ.Start,
                        End: occ.End,
                        IsAllDay: occ.IsAllDay,
                        AttendeeEmails: occ.AttendeeEmails,
                        Location: occ.Location ?? e.Location,
                        IsDuplicate: false,
                        Description: occ.Description ?? e.Description,
                        CalendarColor: calColor,
                        IsRecurring: true,
                        IsReadOnly: isReadOnly,
                        RRule: e.RRule,
                        SourceEventId: e.Id));
                }
            }
            else if (e.End >= start && e.Start <= end)
            {
                mapped.Add(new UiCalendarEventView(
                    Id: e.Id,
                    CalendarId: e.CalendarId,
                    CalendarName: calName,
                    Title: e.Title,
                    Start: e.Start,
                    End: e.End,
                    IsAllDay: e.IsAllDay,
                    AttendeeEmails: e.AttendeeEmails,
                    Location: e.Location,
                    IsDuplicate: false,
                    Description: e.Description,
                    CalendarColor: calColor,
                    IsRecurring: false,
                    IsReadOnly: isReadOnly,
                    RRule: null,
                    SourceEventId: e.Id));
            }
        }

        return CalendarViewHelper.ApplyDeduplication(mapped, calById, deduplicate).Events;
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

    public async Task<IReadOnlyList<UiSendIdentity>> GetSendIdentitiesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        var enabledAccounts = accounts.Where(a => a.Enabled).ToList();
        var list = new List<UiSendIdentity>();
        var firstAccountId = enabledAccounts.FirstOrDefault()?.Id;

        foreach (var account in enabledAccounts)
        {
            var identities = await _store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
            var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in identities.Where(i => i.MaySend && !string.IsNullOrWhiteSpace(i.Email)))
            {
                var email = id.Email.Trim();
                if (!seenEmails.Add(email))
                    continue;
                var displayName = string.IsNullOrWhiteSpace(id.Name) ? account.DisplayName : id.Name.Trim();
                list.Add(new UiSendIdentity(
                    Key: $"{account.Id}:{id.Id}",
                    AccountId: account.Id,
                    IdentityId: id.Id,
                    DisplayName: displayName,
                    Email: email,
                    Provider: account.Provider,
                    SignatureHtml: id.Signature ?? string.Empty,
                    ReplyTo: string.IsNullOrWhiteSpace(id.ReplyTo) ? null : id.ReplyTo.Trim(),
                    IsDefault: id.IsDefault));
            }

            if (!string.IsNullOrWhiteSpace(account.Email) && seenEmails.Add(account.Email.Trim()))
            {
                list.Add(new UiSendIdentity(
                    Key: $"{account.Id}:account-default",
                    AccountId: account.Id,
                    IdentityId: null,
                    DisplayName: string.IsNullOrWhiteSpace(account.DisplayName) ? account.Email.Trim() : account.DisplayName.Trim(),
                    Email: account.Email.Trim(),
                    Provider: account.Provider,
                    IsDefault: identities.Count == 0));
            }
        }

        return list
            .OrderByDescending(i => string.Equals(i.AccountId, firstAccountId, StringComparison.Ordinal) && i.IsDefault)
            .ThenByDescending(i => i.IsDefault)
            .ThenBy(i => i.Email, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<UiDraftSummary>> GetDraftsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var drafts = await _store.ListDraftsAsync(ct: ct).ConfigureAwait(false);
        return drafts
            .Select(d =>
            {
                var text = !string.IsNullOrWhiteSpace(d.BodyText) ? d.BodyText : ComposeHtmlHelper.HtmlToPlainText(d.BodyHtml);
                return new UiDraftSummary(
                    Id: d.Id,
                    AccountId: d.AccountId,
                    IdentityId: d.IdentityId,
                    To: ComposeHtmlHelper.FormatAddressList(d.To),
                    Subject: string.IsNullOrWhiteSpace(d.Subject) ? "(No subject)" : d.Subject,
                    Snippet: ComposeHtmlHelper.BuildSnippet(text, 80),
                    UpdatedAt: d.UpdatedAt,
                    AttachmentCount: d.Attachments.Count);
            })
            .ToList();
    }

    public async Task<UiComposeDraft?> GetDraftAsync(string draftId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var record = await _store.GetDraftAsync(draftId, ct).ConfigureAwait(false);
        if (record is null)
            return null;

        var account = await _store.GetAccountAsync(record.AccountId, ct).ConfigureAwait(false);
        IdentityRecord? identity = null;
        if (!string.IsNullOrWhiteSpace(record.IdentityId) && account is not null)
        {
            var ids = await _store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
            identity = ids.FirstOrDefault(i => string.Equals(i.Id, record.IdentityId, StringComparison.Ordinal));
        }

        var attachments = new List<UiComposeAttachment>();
        foreach (var att in record.Attachments)
        {
            string? localPath = null;
            byte[] bytes = [];
            if (att.Id.StartsWith("file:", StringComparison.Ordinal))
            {
                localPath = att.Id["file:".Length..];
                try
                {
                    if (File.Exists(localPath))
                        bytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Keep metadata even if file was moved/unreadable.
                }
            }
            attachments.Add(new UiComposeAttachment(
                Filename: att.Filename,
                MimeType: att.MimeType,
                Content: bytes,
                IsInline: att.IsInline,
                ContentId: att.IsInline ? att.Filename : null,
                LocalPath: localPath));
        }

        return new UiComposeDraft(
            To: ComposeHtmlHelper.FormatAddressList(record.To),
            Cc: ComposeHtmlHelper.FormatAddressList(record.Cc),
            Bcc: ComposeHtmlHelper.FormatAddressList(record.Bcc),
            Subject: record.Subject,
            BodyText: record.BodyText,
            ReplyToThreadId: record.ThreadId,
            ReplyToMessageId: record.ReplyToMessageId,
            AccountId: record.AccountId,
            IdentityId: record.IdentityId,
            FromEmail: identity?.Email ?? account?.Email,
            FromName: identity?.Name ?? account?.DisplayName,
            ReplyTo: identity?.ReplyTo,
            BodyHtml: record.BodyHtml,
            Attachments: attachments,
            DraftId: record.Id);
    }

    public async Task<string> SaveDraftAsync(UiComposeDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        var account = ResolveTargetAccount(accounts, draft.AccountId, draft.FromEmail);
        if (account is null)
            throw new InvalidOperationException("Add a mail account in Settings -> Accounts before saving drafts.");

        var id = string.IsNullOrWhiteSpace(draft.DraftId) ? $"draft-{Guid.NewGuid():N}" : draft.DraftId!.Trim();
        var bodyHtml = string.IsNullOrWhiteSpace(draft.BodyHtml) ? null : draft.BodyHtml;
        var bodyText = !string.IsNullOrWhiteSpace(draft.BodyText)
            ? draft.BodyText
            : ComposeHtmlHelper.HtmlToPlainText(bodyHtml);

        var attachments = draft.Attachments?.Select((a, idx) => new AttachmentRecord(
            Id: !string.IsNullOrWhiteSpace(a.LocalPath) ? $"file:{a.LocalPath}" : (a.ContentId ?? $"draft-att-{idx}"),
            Filename: a.Filename,
            MimeType: a.MimeType,
            SizeBytes: a.SizeBytes,
            IsInline: a.IsInline)).ToList() ?? [];

        var record = new DraftRecord(
            Id: id,
            AccountId: account.Id,
            IdentityId: string.IsNullOrWhiteSpace(draft.IdentityId) ? null : draft.IdentityId.Trim(),
            ReplyToMessageId: string.IsNullOrWhiteSpace(draft.ReplyToMessageId) ? null : draft.ReplyToMessageId.Trim(),
            ThreadId: string.IsNullOrWhiteSpace(draft.ReplyToThreadId) ? null : draft.ReplyToThreadId.Trim(),
            To: ComposeHtmlHelper.ParseAddressList(draft.To),
            Cc: ComposeHtmlHelper.ParseAddressList(draft.Cc),
            Bcc: ComposeHtmlHelper.ParseAddressList(draft.Bcc),
            Subject: draft.Subject ?? string.Empty,
            BodyText: bodyText,
            BodyHtml: bodyHtml,
            Attachments: attachments,
            UpdatedAt: DateTimeOffset.UtcNow);

        await _store.UpsertDraftAsync(record, ct).ConfigureAwait(false);
        return id;
    }

    public async Task DeleteDraftAsync(string draftId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(draftId))
            return;
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await _store.DeleteDraftAsync(draftId.Trim(), ct).ConfigureAwait(false);
    }

    public async Task SendMessageAsync(UiComposeDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        var (account, matchedIdentity) = await ResolveSendTargetAsync(accounts, draft, ct).ConfigureAwait(false);
        if (account is null)
            throw new InvalidOperationException("No mail account configured. Add an account in Settings -> Accounts.");

        var toList = ComposeHtmlHelper.ParseAddressList(draft.To)
            .Where(a => !string.IsNullOrWhiteSpace(a.Email))
            .ToList();
        var ccList = ComposeHtmlHelper.ParseAddressList(draft.Cc)
            .Where(a => !string.IsNullOrWhiteSpace(a.Email))
            .ToList();
        var bccList = ComposeHtmlHelper.ParseAddressList(draft.Bcc)
            .Where(a => !string.IsNullOrWhiteSpace(a.Email))
            .ToList();

        if (toList.Count == 0 && ccList.Count == 0 && bccList.Count == 0)
            throw new InvalidOperationException("Enter at least one recipient email address.");

        var fromEmail = !string.IsNullOrWhiteSpace(draft.FromEmail)
            ? draft.FromEmail!.Trim()
            : matchedIdentity?.Email ?? account.Email;
        var fromName = !string.IsNullOrWhiteSpace(draft.FromName)
            ? draft.FromName!.Trim()
            : matchedIdentity?.Name ?? account.DisplayName;
        var from = new EmailAddress(fromName, fromEmail);

        EmailAddress? replyTo = null;
        if (!string.IsNullOrWhiteSpace(draft.ReplyTo))
        {
            var parsedReplyTo = ComposeHtmlHelper.ParseSingleAddress(draft.ReplyTo);
            if (!string.IsNullOrWhiteSpace(parsedReplyTo.Email))
                replyTo = parsedReplyTo;
        }
        else if (!string.IsNullOrWhiteSpace(matchedIdentity?.ReplyTo))
        {
            replyTo = ComposeHtmlHelper.ParseSingleAddress(matchedIdentity.ReplyTo);
        }

        var bodyHtml = string.IsNullOrWhiteSpace(draft.BodyHtml) ? null : draft.BodyHtml;
        var bodyText = !string.IsNullOrWhiteSpace(draft.BodyText)
            ? draft.BodyText
            : ComposeHtmlHelper.HtmlToPlainText(bodyHtml);

        var outgoingAttachments = draft.Attachments is { Count: > 0 }
            ? draft.Attachments.Select(a => new OutgoingAttachment(
                Filename: a.Filename,
                MimeType: string.IsNullOrWhiteSpace(a.MimeType) ? ComposeHtmlHelper.InferMimeType(a.Filename) : a.MimeType,
                Content: a.Content,
                IsInline: a.IsInline,
                ContentId: a.ContentId)).ToList()
            : null;

        var now = DateTimeOffset.UtcNow;
        var id = $"msg-local-{Guid.NewGuid():N}";
        var threadId = string.IsNullOrWhiteSpace(draft.ReplyToThreadId) ? $"th-local-{Guid.NewGuid():N}" : draft.ReplyToThreadId!;

        if (!_options.Demo && _syncEngine is SyncEngine concrete && await concrete.HasProviderForAccountAsync(account, ct).ConfigureAwait(false))
        {
            var sendReq = new SendMessageRequest(
                AccountId: account.Id,
                IdentityId: draft.IdentityId ?? matchedIdentity?.Id,
                From: from,
                To: toList,
                Cc: ccList,
                Bcc: bccList,
                Subject: draft.Subject,
                BodyText: bodyText,
                BodyHtml: bodyHtml,
                InReplyTo: string.IsNullOrWhiteSpace(draft.ReplyToMessageId) ? null : draft.ReplyToMessageId,
                References: string.IsNullOrWhiteSpace(draft.References) ? null : draft.References,
                Attachments: outgoingAttachments,
                ReplyTo: replyTo,
                ThreadId: string.IsNullOrWhiteSpace(draft.ReplyToThreadId) ? null : draft.ReplyToThreadId);
            var sentId = await concrete.SendMessageAsync(account.Id, sendReq, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(sentId))
                id = sentId;
        }

        var storedAttachments = draft.Attachments?.Select((a, idx) => new AttachmentRecord(
            Id: !string.IsNullOrWhiteSpace(a.ContentId) ? a.ContentId! : $"sent-att-{idx}",
            Filename: a.Filename,
            MimeType: string.IsNullOrWhiteSpace(a.MimeType) ? ComposeHtmlHelper.InferMimeType(a.Filename) : a.MimeType,
            SizeBytes: a.SizeBytes,
            IsInline: a.IsInline)).ToList() ?? [];

        var msg = new MessageRecord(
            Id: id,
            AccountId: account.Id,
            ThreadId: threadId,
            From: from,
            To: toList,
            Cc: ccList,
            Subject: draft.Subject,
            Snippet: ComposeHtmlHelper.BuildSnippet(bodyText, 120),
            BodyText: bodyText,
            Date: now,
            IsRead: true,
            IsStarred: false,
            HasListUnsubscribe: false,
            AuthResults: string.Empty,
            Labels: ["Sent"],
            Attachments: storedAttachments,
            LinkHosts: [],
            BodyHtml: bodyHtml);

        await _store.UpsertMessagesAsync([msg], ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(draft.DraftId))
            await _store.DeleteDraftAsync(draft.DraftId.Trim(), ct).ConfigureAwait(false);
    }

    private static AccountRecord? ResolveTargetAccount(IReadOnlyList<AccountRecord> accounts, string? accountId, string? fromEmail)
    {
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            var byId = accounts.FirstOrDefault(a => string.Equals(a.Id, accountId.Trim(), StringComparison.Ordinal));
            if (byId is not null)
                return byId;
        }
        if (!string.IsNullOrWhiteSpace(fromEmail))
        {
            var byEmail = accounts.FirstOrDefault(a => string.Equals(a.Email, fromEmail.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byEmail is not null)
                return byEmail;
        }
        return accounts.FirstOrDefault(a => a.Enabled) ?? accounts.FirstOrDefault();
    }

    private async Task<(AccountRecord? Account, IdentityRecord? Identity)> ResolveSendTargetAsync(
        IReadOnlyList<AccountRecord> accounts,
        UiComposeDraft draft,
        CancellationToken ct)
    {
        AccountRecord? account = null;
        IdentityRecord? identity = null;

        if (!string.IsNullOrWhiteSpace(draft.AccountId))
            account = accounts.FirstOrDefault(a => string.Equals(a.Id, draft.AccountId.Trim(), StringComparison.Ordinal));

        if (account is not null)
        {
            var ids = await _store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(draft.IdentityId))
                identity = ids.FirstOrDefault(i => string.Equals(i.Id, draft.IdentityId.Trim(), StringComparison.Ordinal));
            if (identity is null && !string.IsNullOrWhiteSpace(draft.FromEmail))
                identity = ids.FirstOrDefault(i => string.Equals(i.Email, draft.FromEmail.Trim(), StringComparison.OrdinalIgnoreCase));
            identity ??= ids.FirstOrDefault(i => i.IsDefault);
            return (account, identity);
        }

        if (!string.IsNullOrWhiteSpace(draft.IdentityId) || !string.IsNullOrWhiteSpace(draft.FromEmail))
        {
            foreach (var candidate in accounts)
            {
                var ids = await _store.GetIdentitiesAsync(candidate.Id, ct).ConfigureAwait(false);
                var matched = !string.IsNullOrWhiteSpace(draft.IdentityId)
                    ? ids.FirstOrDefault(i => string.Equals(i.Id, draft.IdentityId.Trim(), StringComparison.Ordinal))
                    : null;
                matched ??= !string.IsNullOrWhiteSpace(draft.FromEmail)
                    ? ids.FirstOrDefault(i => string.Equals(i.Email, draft.FromEmail.Trim(), StringComparison.OrdinalIgnoreCase))
                    : null;
                if (matched is not null)
                    return (candidate, matched);
            }
        }

        account = ResolveTargetAccount(accounts, draft.AccountId, draft.FromEmail);
        if (account is not null)
        {
            var ids = await _store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
            identity = ids.FirstOrDefault(i => i.IsDefault) ?? ids.FirstOrDefault();
        }
        return (account, identity);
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
        var baseId = !string.IsNullOrWhiteSpace(calendarEvent.SourceEventId)
            ? calendarEvent.SourceEventId!
            : calendarEvent.Id;
        var id = string.IsNullOrWhiteSpace(baseId) ? $"ev-{Guid.NewGuid():N}" : baseId;
        var calendars = await _store.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        var calId = string.IsNullOrWhiteSpace(calendarEvent.CalendarId)
            ? calendars.FirstOrDefault(c => !c.IsReadOnly)?.Id ?? calendars.FirstOrDefault()?.Id ?? "default"
            : calendarEvent.CalendarId;
        await _store.UpsertCalendarEventsAsync([
            new CalendarEventRecord(
                id,
                calId,
                calendarEvent.Title,
                calendarEvent.Start,
                calendarEvent.End,
                calendarEvent.AttendeeEmails,
                calendarEvent.IsAllDay,
                calendarEvent.Location,
                calendarEvent.Description,
                calendarEvent.RRule)
        ], ct).ConfigureAwait(false);
    }

    public async Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(eventId))
            return;
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await _store.DeleteCalendarEventAsync(eventId.Trim(), ct).ConfigureAwait(false);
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
