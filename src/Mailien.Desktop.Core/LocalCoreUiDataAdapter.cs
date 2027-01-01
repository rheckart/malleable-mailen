using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.UI.Services;

namespace Mailien.Desktop;

/// <summary>
/// Real desktop adapter wiring <see cref="IMailienUiDataAdapter"/> to <see cref="LocalDbStore"/>,
/// <see cref="IQueryEngine"/>, <see cref="ISyncEngine"/>, <see cref="IScamShieldEngine"/>,
/// AngleSharp-based <see cref="HtmlEmailSanitizer"/>, <see cref="LensRuntime"/>, and <see cref="DemoSeedProvider"/>.
/// </summary>
public sealed partial class LocalCoreUiDataAdapter(
    LocalDbStore store,
    IQueryEngine queryEngine,
    ISyncEngine syncEngine,
    IScamShieldEngine scamShield,
    IHtmlEmailSanitizer sanitizer,
    LensRuntime lensRuntime,
    DesktopLaunchOptions options) : IMailienUiDataAdapter, IDisposable
{
    readonly LocalDbStore store = store ?? throw new ArgumentNullException(nameof(store));
    readonly IQueryEngine queryEngine = queryEngine ?? throw new ArgumentNullException(nameof(queryEngine));
    readonly ISyncEngine syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
    readonly IScamShieldEngine scamShield = scamShield ?? throw new ArgumentNullException(nameof(scamShield));
    readonly IHtmlEmailSanitizer sanitizer = sanitizer ?? throw new ArgumentNullException(nameof(sanitizer));
    readonly LensRuntime lensRuntime = lensRuntime ?? throw new ArgumentNullException(nameof(lensRuntime));
    readonly DesktopLaunchOptions options = options ?? throw new ArgumentNullException(nameof(options));
    readonly SemaphoreSlim initGate = new(1, 1);
    readonly ConcurrentDictionary<(string MessageId, long DateTicks, int LocalScamScore, bool HasListUnsubscribe), IReadOnlyList<string>> lensChipCache = new();
    bool initialized;

    public void Dispose() => initGate.Dispose();

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (initialized)
            return;

        await initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (initialized)
                return;

            await this.store.InitializeAsync(ct).ConfigureAwait(false);
            if (this.options.Demo)
            {
                var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
                if (accounts.Count == 0)
                    _ = await DemoSeedProvider.SeedAsync(this.store, ct: ct).ConfigureAwait(false);
            }
            initialized = true;
        }
        finally
        {
            _ = initGate.Release();
        }
    }

    public async Task<IReadOnlyList<UiScopeItem>> GetScopesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var threads = await this.store.ListThreadsAsync(limit: 500, ct: ct).ConfigureAwait(false);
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
            new("lbl-scam", "Security", "Scam Review", "scam.score:>=25", await this.store.CountHighRiskThreadsAsync(25, ct).ConfigureAwait(false), "shield")
        };

        var customLabels = threads
            .SelectMany(t => t.Labels)
            .Where(UserLabelResolver.IsUserLabel)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase);

        foreach (string? label in customLabels)
        {
            string queryToken = label.Any(char.IsWhiteSpace)
                ? $"label:\"{label.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
                : $"label:{label}";
            scopes.Add(new UiScopeItem($"lbl-{label.ToLowerInvariant()}", "Labels", label, queryToken, CountUnread(label), "tag"));
        }

        return scopes;
    }

    public async Task<IReadOnlyList<UiThreadSummary>> QueryThreadsAsync(string query, string? sort = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        string effectiveQuery = query ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(sort) && !effectiveQuery.Contains("sort:", StringComparison.OrdinalIgnoreCase))
            effectiveQuery = $"{effectiveQuery} sort:{sort}".Trim();

        var threads = await this.queryEngine.QueryThreadsAsync(effectiveQuery, limit: 200, offset: 0, ct: ct).ConfigureAwait(false);
        var contacts = await this.store.GetContactsAsync(limit: 1000, ct: ct).ConfigureAwait(false);
        var contactEmails = new HashSet<string>(
            contacts.SelectMany(c => c.Emails).Select(e => e.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var threadIds = threads.Select(static t => t.Id).ToList();
        var briefsByThread = await this.store.GetThreadMessageBriefsAsync(threadIds, ct).ConfigureAwait(false);

        var summaries = new List<UiThreadSummary>(threads.Count);
        foreach (var th in threads)
        {
            _ = briefsByThread.TryGetValue(th.Id, out var briefs);
            var latest = briefs is { Count: > 0 } ? briefs[0] : null;
            string senderName = latest?.FromName ?? string.Empty;
            string senderEmail = latest?.FromEmail ?? string.Empty;
            bool hasUnsub = briefs is { Count: > 0 } && briefs.Any(static m => m.HasListUnsubscribe);
            bool inContacts = !string.IsNullOrEmpty(senderEmail) && contactEmails.Contains(senderEmail);
            int scamScore = briefs is { Count: > 0 } ? briefs.Max(static m => m.LocalScamScore) : 0;
            var chips = latest is null ? [] : GetOrBuildLensChips(latest);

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
        var msgs = await this.store.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
        bool threadAllowed = await this.store.IsRemoteImageAllowedAsync("thread", threadId, ct).ConfigureAwait(false);
        var result = new List<UiMessageView>(msgs.Count);

        foreach (var m in msgs.OrderBy(m => m.Date))
        {
            bool senderAllowed = await this.store.IsRemoteImageAllowedAsync("sender", m.From.Email, ct).ConfigureAwait(false);
            bool allow = allowRemoteImages || threadAllowed || senderAllowed;
            bool hasHtml = !string.IsNullOrWhiteSpace(m.BodyHtml) || HtmlTagRegex().IsMatch(m.BodyText);
            string rawHtml = !string.IsNullOrWhiteSpace(m.BodyHtml) ? m.BodyHtml! : FormatMessageHtml(m.BodyText);
            var sanitized = this.sanitizer.Sanitize(rawHtml, allow);
            var webSanitized = HtmlEmailSanitizer.SanitizeForWebEngine(rawHtml, allow);
            bool hasBlockedRemoteImages = sanitized.HasBlockedRemoteImages || webSanitized.HasBlockedRemoteImages;
            var blockedImageUrls = MergeBlockedImageUrls(sanitized.BlockedImageUrls, webSanitized.BlockedImageUrls);

            result.Add(new UiMessageView(
                m.Id, m.ThreadId, m.From, m.To, m.Cc, m.Subject, m.BodyText,
                sanitized.Html, m.Date, m.IsRead, m.IsStarred, m.HasListUnsubscribe,
                m.AuthResults, hasBlockedRemoteImages, blockedImageUrls,
                m.Attachments, m.Labels, m.LocalScamScore, hasHtml, RichHtmlDocument: webSanitized.Html,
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
            targetMessages = [.. (await this.store.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false))];
        }
        else
        {
            var threads = await this.store.ListThreadsAsync(limit: 50, ct: ct).ConfigureAwait(false);
            targetMessages = [];
            foreach (var th in threads)
                targetMessages.AddRange(await this.store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false));
        }

        var cards = new List<UiLensCardView>();
        foreach (var msg in targetMessages.OrderByDescending(m => m.Date))
        {
            foreach (var builtIn in BuiltInLenses.All)
            {
                if (namespaces is { Count: > 0 } &&
                    !namespaces.Any(ns => string.Equals(ns, builtIn.Spec.AnnotationNamespace, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var eval = builtIn.Evaluate(msg);
                if (!eval.Matched)
                    continue;

                var cardSpec = builtIn.Spec.Card;
                string severity = string.IsNullOrWhiteSpace(cardSpec?.Severity) ? "info" : cardSpec.Severity;
                string title = string.IsNullOrWhiteSpace(cardSpec?.Title) ? builtIn.Name : cardSpec.Title;
                string? badge = cardSpec?.Badge;
                string subtitle = msg.From.Name;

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
        var accounts = (await this.store.GetAccountsAsync(ct).ConfigureAwait(false))
            .ToDictionary(a => a.Id, a => a.Email, StringComparer.Ordinal);
        var calendars = await this.store.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        return [.. calendars
            .Select(c => new UiCalendarInfo(
                Id: c.Id,
                AccountId: c.AccountId,
                AccountEmail: accounts.TryGetValue(c.AccountId, out string? email) ? email : string.Empty,
                Name: c.Name,
                Color: CalendarViewHelper.SafeColor(c.Color),
                IsDefault: c.IsDefault,
                IsReadOnly: c.IsReadOnly,
                IsVisible: c.IsVisible))
            .OrderByDescending(c => c.IsDefault)
            .ThenBy(c => c.AccountEmail, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task SetCalendarVisibleAsync(string calendarId, bool isVisible, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(calendarId))
            return;
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var calendars = await this.store.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        var target = calendars.FirstOrDefault(c => string.Equals(c.Id, calendarId, StringComparison.Ordinal));
        if (target is null || target.IsVisible == isVisible)
            return;
        await this.store.UpsertCalendarAsync(target with { IsVisible = isVisible }, ct).ConfigureAwait(false);
    }

    public async Task<bool> GetCalendarDeduplicateAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        string? raw = await this.store.GetSettingAsync(CalendarViewHelper.SettingDeduplicateEvents, ct).ConfigureAwait(false);
        return string.Equals(raw?.Trim(), "1", StringComparison.Ordinal)
               || string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task SetCalendarDeduplicateAsync(bool enabled, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(CalendarViewHelper.SettingDeduplicateEvents, enabled ? "1" : "0", ct).ConfigureAwait(false);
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
        var events = await this.store.GetCalendarEventsAsync(start, end, ct: ct).ConfigureAwait(false);

        var mapped = new List<UiCalendarEventView>(events.Count);
        foreach (var e in events)
        {
            bool hasCal = calById.TryGetValue(e.CalendarId, out var cal);
            if (!includeHiddenCalendars && hasCal && !cal!.IsVisible)
                continue;

            string calName = cal?.Name ?? e.CalendarId;
            string calColor = cal?.Color ?? CalendarViewHelper.SafeColor(null);
            bool isReadOnly = cal?.IsReadOnly ?? false;
            bool isRecurring = !string.IsNullOrWhiteSpace(e.RRule);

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
                    Attendees: [.. e.AttendeeEmails.Select(em => new IcalAttendee(em))]);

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
            ? await this.store.GetContactsAsync(limit: 500, ct: ct).ConfigureAwait(false)
            : await this.store.SearchContactsAsync(query.Trim(), limit: 200, ct: ct).ConfigureAwait(false);

        IEnumerable<ContactRecord> filtered = contacts;
        if (!string.IsNullOrWhiteSpace(group))
            filtered = filtered.Where(c => c.Groups.Any(g => string.Equals(g, group, StringComparison.OrdinalIgnoreCase)));

        return [.. filtered
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(c => new UiContactView(c.Id, c.DisplayName, c.Emails, c.Groups))];
    }

    public async Task<UiDossierView?> GetDossierAsync(string? senderEmail, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(senderEmail))
            return null;

        string email = senderEmail.Trim();
        var matchingContacts = await this.store.SearchContactsAsync(email, limit: 10, ct: ct).ConfigureAwait(false);
        var contact = matchingContacts.FirstOrDefault(c => c.Emails.Any(e => string.Equals(e, email, StringComparison.OrdinalIgnoreCase)));

        string domain = ExtractDomain(email);
        var intel = string.IsNullOrEmpty(domain) ? null : await this.store.GetDomainIntelAsync(domain, ct).ConfigureAwait(false);

        var recentThreads = (await QueryThreadsAsync($"from:{email}", "date_desc", ct).ConfigureAwait(false)).Take(5).ToList();
        var meetings = (await GetCalendarEventsAsync("month", ct).ConfigureAwait(false))
            .Where(e => e.AttendeeEmails.Any(a => string.Equals(a, email, StringComparison.OrdinalIgnoreCase)))
            .Take(5)
            .ToList();

        string displayName = contact?.DisplayName ?? recentThreads.FirstOrDefault()?.SenderName ?? email;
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
        var records = await this.queryEngine.QueryAnnotationsAsync(@namespace, query, limit: 200, ct: ct).ConfigureAwait(false);
        var rows = new List<UiAnnotationRow>(records.Count);
        foreach (var rec in records)
        {
            var fields = ParseJsonFields(rec.JsonPayload);
            string threadId = rec.EntityType.Equals("thread", StringComparison.OrdinalIgnoreCase)
                ? rec.EntityId
                : (await this.store.GetMessageAsync(rec.EntityId, ct).ConfigureAwait(false))?.ThreadId ?? rec.EntityId;
            rows.Add(new UiAnnotationRow(rec.EntityId, threadId, rec.Namespace, rec.UpdatedAt, fields));
        }

        return !string.IsNullOrWhiteSpace(sortBy)
            ? rows.OrderBy(r => r.Fields.TryGetValue(sortBy, out string? val) ? val : string.Empty, StringComparer.OrdinalIgnoreCase).ToList()
            : [.. rows.OrderByDescending(r => r.UpdatedAt)];
    }

    public async Task<IReadOnlyList<UiScamAlertView>> GetScamAlertsAsync(int minScore = 25, bool includeTrusted = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var trusted = (await this.store.GetTrustedSendersAsync(ct).ConfigureAwait(false))
            .Select(t => t.SenderEmail)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var assessments = (await this.store.ListScamAssessmentsAsync(limit: 200, ct: ct).ConfigureAwait(false))
            .ToDictionary(a => a.MessageId, StringComparer.Ordinal);

        var threads = await this.store.ListThreadsAsync(limit: 200, ct: ct).ConfigureAwait(false);
        var alerts = new List<UiScamAlertView>();
        foreach (var th in threads)
        {
            var msgs = await this.store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
            foreach (var msg in msgs)
            {
                _ = assessments.TryGetValue(msg.Id, out var assessment);
                int score = Math.Max(msg.LocalScamScore, assessment?.LocalScore ?? 0);
                if (score < minScore)
                    continue;

                bool isTrusted = trusted.Contains(msg.From.Email);
                if (!includeTrusted && isTrusted)
                    continue;

                string domain = ExtractDomain(msg.From.Email);
                var intel = assessment?.DomainIntel ?? (string.IsNullOrEmpty(domain) ? null : await this.store.GetDomainIntelAsync(domain, ct).ConfigureAwait(false));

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

        return [.. alerts.OrderByDescending(a => a.LocalScore)];
    }

    public Task ApplyThreadActionAsync(string threadId, string action, string? value = null, CancellationToken ct = default) =>
        ApplyThreadsActionAsync([threadId], action, value, ct);

    public async Task ApplyThreadsActionAsync(IReadOnlyList<string> threadIds, string action, string? value = null, CancellationToken ct = default)
    {
        if (threadIds is null || threadIds.Count == 0)
            return;

        var targets = threadIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (targets.Count == 0)
            return;

        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        string normalized = action.ToLowerInvariant();
        if (normalized == "scam_check")
        {
            foreach (string threadId in targets)
            {
                var fullMsgs = await this.store.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
                if (fullMsgs.Count == 0)
                    continue;
                var latest = fullMsgs.OrderByDescending(static m => m.Date).First();
                _ = await this.scamShield.AssessMessageAsync(latest, allowRemoteAi: true, ct: ct).ConfigureAwait(false);
            }
            return;
        }

        var threadMeta = new List<(string ThreadId, IReadOnlyList<ThreadMessageMetadata> Meta)>(targets.Count);
        foreach (string threadId in targets)
        {
            var meta = await this.store.GetThreadMessageMetadataAsync(threadId, ct).ConfigureAwait(false);
            if (meta.Count > 0)
                threadMeta.Add((threadId, meta));
        }

        if (threadMeta.Count == 0)
            return;

        string effectiveAction = normalized switch
        {
            "toggle_read" => threadMeta.Any(static entry => entry.Meta.Any(static m => !m.IsRead)) ? "mark_read" : "mark_unread",
            "toggle_star" => threadMeta.Any(static entry => entry.Meta.Any(static m => !m.IsStarred)) ? "star" : "unstar",
            _ => normalized
        };

        var accountsToFlush = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (threadId, meta) in threadMeta)
        {
            string accountId = meta[0].AccountId;
            var ids = meta.Select(static m => m.MessageId).ToList();

            MailMutationRequest? req = effectiveAction switch
            {
                "archive" => new(accountId, MailMutationKind.Archive, ids, ThreadId: threadId),
                "trash" => new(accountId, MailMutationKind.Trash, ids, ThreadId: threadId),
                "purge" => new(accountId, MailMutationKind.PermanentDelete, ids, ThreadId: threadId),
                "mark_read" => new(accountId, MailMutationKind.MarkRead, ids, ThreadId: threadId),
                "mark_unread" => new(accountId, MailMutationKind.MarkUnread, ids, ThreadId: threadId),
                "star" => new(accountId, MailMutationKind.Star, ids, ThreadId: threadId),
                "unstar" => new(accountId, MailMutationKind.Unstar, ids, ThreadId: threadId),
                "label" or "add_label" when !string.IsNullOrWhiteSpace(value) => new(accountId, MailMutationKind.AddLabel, ids, Label: value.Trim(), ThreadId: threadId),
                "remove_label" when !string.IsNullOrWhiteSpace(value) => new(accountId, MailMutationKind.RemoveLabel, ids, Label: value.Trim(), ThreadId: threadId),
                _ => null
            };

            if (req is not null)
            {
                await this.syncEngine.EnqueueMutationAsync(req, ct).ConfigureAwait(false);
                _ = accountsToFlush.Add(accountId);
                continue;
            }

            if (string.Equals(effectiveAction, "snooze", StringComparison.OrdinalIgnoreCase))
            {
                int hours = 16;
                if (int.TryParse(value, out int parsedHours) && parsedHours > 0)
                    hours = parsedHours;
                await this.syncEngine.EnqueueMutationAsync(new(accountId, MailMutationKind.RemoveLabel, ids, Label: "Inbox", ThreadId: threadId), ct).ConfigureAwait(false);
                await this.syncEngine.EnqueueMutationAsync(new(accountId, MailMutationKind.AddLabel, ids, Label: "Snoozed", ThreadId: threadId), ct).ConfigureAwait(false);
                _ = accountsToFlush.Add(accountId);
                var until = DateTimeOffset.UtcNow.AddHours(hours);
                await this.store.UpsertAnnotationAsync(new AnnotationRecord(
                    "thread",
                    threadId,
                    "mailien.snooze",
                    new JsonObject { ["until"] = until.ToString("O") }.ToJsonString(),
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
            }
        }

        if (!this.options.Demo)
        {
            foreach (string accountId in accountsToFlush)
                _ = FlushOutboxBestEffortAsync(accountId);
        }
    }

    public async Task AllowRemoteImagesForSenderAsync(string senderEmail, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(senderEmail))
            await this.store.UpsertRemoteImageAllowEntryAsync(new RemoteImageAllowEntry("sender", senderEmail.Trim().ToLowerInvariant(), DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
    }

    public async Task SetScamVerdictAsync(string messageId, string verdict, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await this.scamShield.SetUserVerdictAsync(messageId, verdict, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UiSendIdentity>> GetSendIdentitiesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
        var enabledAccounts = accounts.Where(a => a.Enabled).ToList();
        var list = new List<UiSendIdentity>();
        string? firstAccountId = enabledAccounts.FirstOrDefault()?.Id;

        foreach (var account in enabledAccounts)
        {
            var identities = await this.store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
            var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in identities.Where(i => i.MaySend && !string.IsNullOrWhiteSpace(i.Email)))
            {
                string email = id.Email.Trim();
                if (!seenEmails.Add(email))
                    continue;
                string displayName = string.IsNullOrWhiteSpace(id.Name) ? account.DisplayName : id.Name.Trim();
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

        return [.. list
            .OrderByDescending(i => string.Equals(i.AccountId, firstAccountId, StringComparison.Ordinal) && i.IsDefault)
            .ThenByDescending(i => i.IsDefault)
            .ThenBy(i => i.Email, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<IReadOnlyList<UiDraftSummary>> GetDraftsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var drafts = await this.store.ListDraftsAsync(ct: ct).ConfigureAwait(false);
        return [.. drafts
            .Select(d =>
            {
                string text = !string.IsNullOrWhiteSpace(d.BodyText) ? d.BodyText : ComposeHtmlHelper.HtmlToPlainText(d.BodyHtml);
                return new UiDraftSummary(
                    Id: d.Id,
                    AccountId: d.AccountId,
                    IdentityId: d.IdentityId,
                    To: ComposeHtmlHelper.FormatAddressList(d.To),
                    Subject: string.IsNullOrWhiteSpace(d.Subject) ? "(No subject)" : d.Subject,
                    Snippet: ComposeHtmlHelper.BuildSnippet(text, 80),
                    UpdatedAt: d.UpdatedAt,
                    AttachmentCount: d.Attachments.Count);
            })];
    }

    public async Task<UiComposeDraft?> GetDraftAsync(string draftId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var record = await this.store.GetDraftAsync(draftId, ct).ConfigureAwait(false);
        if (record is null)
            return null;

        var account = await this.store.GetAccountAsync(record.AccountId, ct).ConfigureAwait(false);
        IdentityRecord? identity = null;
        if (!string.IsNullOrWhiteSpace(record.IdentityId) && account is not null)
        {
            var ids = await this.store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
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

        var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
        var account = ResolveTargetAccount(accounts, draft.AccountId, draft.FromEmail) ?? throw new InvalidOperationException("Add a mail account in Settings -> Accounts before saving drafts.");
        string id = string.IsNullOrWhiteSpace(draft.DraftId) ? $"draft-{Guid.NewGuid():N}" : draft.DraftId!.Trim();
        string? bodyHtml = string.IsNullOrWhiteSpace(draft.BodyHtml) ? null : draft.BodyHtml;
        string bodyText = !string.IsNullOrWhiteSpace(draft.BodyText)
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

        await this.store.UpsertDraftAsync(record, ct).ConfigureAwait(false);
        return id;
    }

    public async Task DeleteDraftAsync(string draftId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(draftId))
            return;
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await this.store.DeleteDraftAsync(draftId.Trim(), ct).ConfigureAwait(false);
    }

    public async Task SendMessageAsync(UiComposeDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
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

        string fromEmail = !string.IsNullOrWhiteSpace(draft.FromEmail)
            ? draft.FromEmail!.Trim()
            : matchedIdentity?.Email ?? account.Email;
        string fromName = !string.IsNullOrWhiteSpace(draft.FromName)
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

        string? bodyHtml = string.IsNullOrWhiteSpace(draft.BodyHtml) ? null : draft.BodyHtml;
        string bodyText = !string.IsNullOrWhiteSpace(draft.BodyText)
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
        string id = $"msg-local-{Guid.NewGuid():N}";
        string threadId = string.IsNullOrWhiteSpace(draft.ReplyToThreadId) ? $"th-local-{Guid.NewGuid():N}" : draft.ReplyToThreadId!;

        if (!this.options.Demo && this.syncEngine is SyncEngine concrete && await concrete.HasProviderForAccountAsync(account, ct).ConfigureAwait(false))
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
            string sentId = await concrete.SendMessageAsync(account.Id, sendReq, ct).ConfigureAwait(false);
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

        await this.store.UpsertMessagesAsync([msg], ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(draft.DraftId))
            await this.store.DeleteDraftAsync(draft.DraftId.Trim(), ct).ConfigureAwait(false);
    }

    static AccountRecord? ResolveTargetAccount(IReadOnlyList<AccountRecord> accounts, string? accountId, string? fromEmail)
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
        return accounts.FirstOrDefault(a => a.Enabled) ?? (accounts.Count > 0 ? accounts[0] : null);
    }

    async Task<(AccountRecord? Account, IdentityRecord? Identity)> ResolveSendTargetAsync(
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
            var ids = await this.store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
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
                var ids = await this.store.GetIdentitiesAsync(candidate.Id, ct).ConfigureAwait(false);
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
            var ids = await this.store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
            identity = ids.FirstOrDefault(i => i.IsDefault) ?? (ids.Count > 0 ? ids[0] : null);
        }
        return (account, identity);
    }

    async Task FlushOutboxBestEffortAsync(string accountId)
    {
        try
        {
            _ = await this.syncEngine.FlushOutboxAsync(accountId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await this.store.AddErrorLogAsync(new ErrorLogEntry(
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
        string id = string.IsNullOrWhiteSpace(contact.Id) ? $"c-{Guid.NewGuid():N}" : contact.Id;
        await this.store.UpsertContactsAsync([new ContactRecord(id, contact.DisplayName, contact.Emails, contact.Groups)], ct).ConfigureAwait(false);
    }

    public async Task SaveCalendarEventAsync(UiCalendarEventView calendarEvent, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        string baseId = !string.IsNullOrWhiteSpace(calendarEvent.SourceEventId)
            ? calendarEvent.SourceEventId!
            : calendarEvent.Id;
        string id = string.IsNullOrWhiteSpace(baseId) ? $"ev-{Guid.NewGuid():N}" : baseId;
        var calendars = await this.store.GetCalendarsAsync(ct: ct).ConfigureAwait(false);
        string calId = string.IsNullOrWhiteSpace(calendarEvent.CalendarId)
            ? calendars.FirstOrDefault(c => !c.IsReadOnly)?.Id ?? (calendars.Count > 0 ? calendars[0].Id : "default")
            : calendarEvent.CalendarId;
        await this.store.UpsertCalendarEventsAsync([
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
        await this.store.DeleteCalendarEventAsync(eventId.Trim(), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SimulationEmail>> GetSimulationSampleAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        return await BuildSimulationSampleAsync(this.store, ct).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<SimulationEmail>> BuildSimulationSampleAsync(ILocalStore store, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var accounts = await store.GetAccountsAsync(ct).ConfigureAwait(false);
        var primary = accounts.Count > 0 ? accounts[0] : null;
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

            string domain = ExtractDomain(latest.From.Email);
            var intel = string.IsNullOrEmpty(domain) ? null : await store.GetDomainIntelAsync(domain, ct).ConfigureAwait(false);
            var domainView = intel is not null
                ? new DomainIntelView(intel.Domain, intel.AgeDays, intel.Registrar, intel.HasMxRecord, intel.HasWebRecord, intel.EspHint)
                : new DomainIntelView(domain, -1, "Unknown", true, true, "unknown");

            var msgView = new MessageView(
                latest.Id, latest.ThreadId, latest.Subject, latest.BodyText, latest.Snippet,
                new EmailAddressView(latest.From.Name, latest.From.Email),
                [.. latest.To.Select(x => new EmailAddressView(x.Name, x.Email))],
                [.. latest.Cc.Select(x => new EmailAddressView(x.Name, x.Email))],
                latest.Date, latest.IsRead, latest.IsStarred, latest.HasListUnsubscribe, latest.AuthResults,
                [.. latest.Labels],
                [.. latest.Attachments.Select(a => new AttachmentView(a.Filename, a.MimeType, a.SizeBytes))],
                [.. latest.LinkHosts], latest.LocalScamScore);

            var threadView = new ThreadView(th.Id, th.Subject, th.MessageCount, th.UnreadCount, th.IsStarred, [.. th.Labels]);
            bool inContacts = contactEmails.Contains(latest.From.Email);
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
        string normalized = (action ?? string.Empty).Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "copy":
            case "copy_code":
            case "copy_text":
            case "copy_and_trash":
                string textToCopy = ResolveCopyText(card, parameters);
                if (string.IsNullOrEmpty(textToCopy))
                    return new UiMailboxActionResult(false, "No text available to copy.");
                if (normalized == "copy_and_trash")
                {
                    var threadMeta = await this.store.GetThreadMessageMetadataAsync(card.ThreadId, ct).ConfigureAwait(false);
                    bool alreadyInTrash = threadMeta.Count > 0
                        && threadMeta.All(static m => m.Labels.Contains("trash", StringComparer.OrdinalIgnoreCase));
                    await ApplyThreadActionAsync(card.ThreadId, alreadyInTrash ? "purge" : "trash", ct: ct).ConfigureAwait(false);
                    return new UiMailboxActionResult(
                        true,
                        alreadyInTrash
                            ? $"Copied {textToCopy} and deleted email."
                            : $"Copied {textToCopy} and moved email to Trash.",
                        ClipboardText: textToCopy);
                }
                return new UiMailboxActionResult(
                    true,
                    $"Copied {textToCopy}.",
                    ClipboardText: textToCopy);
            case "archive":
                await ApplyThreadActionAsync(card.ThreadId, "archive", ct: ct).ConfigureAwait(false);
                return new UiMailboxActionResult(true, "Thread archived.");
            case "trust_sender":
                var msg = await this.store.GetMessageAsync(card.MessageId, ct).ConfigureAwait(false);
                if (msg is not null)
                    await this.store.UpsertTrustedSenderAsync(new ScamTrustedSender(msg.From.Email.ToLowerInvariant(), DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                await this.scamShield.SetUserVerdictAsync(card.MessageId, "safe", ct).ConfigureAwait(false);
                return new UiMailboxActionResult(true, "Sender marked trusted.");
            case "block_sender":
                var blockedMsg = await this.store.GetMessageAsync(card.MessageId, ct).ConfigureAwait(false);
                if (blockedMsg is not null)
                    await this.store.UpsertBlockedEntryAsync(new ScamBlockedEntry("sender", blockedMsg.From.Email.ToLowerInvariant(), "Blocked from lens card", DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                await this.scamShield.SetUserVerdictAsync(card.MessageId, "scam", ct).ConfigureAwait(false);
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

    static readonly string[] CopyParamKeys = ["text", "value"];

    static string ResolveCopyText(UiLensCardView card, IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is not null)
        {
            foreach (string key in CopyParamKeys)
            {
                if (!parameters.TryGetValue(key, out object? rawParam) || rawParam is null)
                    continue;

                string template = rawParam.ToString() ?? string.Empty;
                string rendered = template;
                foreach (var (fieldKey, val) in card.Fields)
                    rendered = rendered.Replace($"{{{{{fieldKey}}}}}", val ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                rendered = rendered.Trim();
                if (!string.IsNullOrEmpty(rendered) && !rendered.Contains("{{", StringComparison.Ordinal))
                    return rendered;
            }
        }

        if (card.Fields.TryGetValue("code", out string? code) && !string.IsNullOrWhiteSpace(code))
            return code.Trim();

        foreach (string val in card.Fields.Values)
        {
            if (!string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }

        return string.Empty;
    }

    IReadOnlyList<string> GetOrBuildLensChips(ThreadMessageBrief brief)
    {
        var key = (brief.MessageId, brief.Date.UtcTicks, brief.LocalScamScore, brief.HasListUnsubscribe);
        if (lensChipCache.TryGetValue(key, out var cached))
            return cached;

        if (lensChipCache.Count > 4096)
            lensChipCache.Clear();

        var lightweight = new MessageRecord(
            Id: brief.MessageId,
            AccountId: brief.AccountId,
            ThreadId: brief.ThreadId,
            From: new EmailAddress(brief.FromName, brief.FromEmail),
            To: [],
            Cc: [],
            Subject: brief.Subject,
            Snippet: brief.Snippet,
            BodyText: brief.BodyTextPrefix,
            Date: brief.Date,
            IsRead: brief.IsRead,
            IsStarred: brief.IsStarred,
            HasListUnsubscribe: brief.HasListUnsubscribe,
            AuthResults: brief.AuthResults,
            Labels: brief.Labels,
            Attachments: brief.Attachments,
            LinkHosts: [],
            LocalScamScore: brief.LocalScamScore,
            BodyHtml: brief.BodyHtmlPrefix);
        var chips = BuildLensChips(lightweight);
        lensChipCache[key] = chips;
        return chips;
    }

    List<string> BuildLensChips(MessageRecord msg)
    {
        var chips = new List<string>();
        foreach (var eval in this.lensRuntime.EvaluateAllBuiltIns(msg))
        {
            if (!eval.Matched)
                continue;
            chips.Add(eval.LensId switch
            {
                OtpLens.LensId when eval.Fields.TryGetValue("code", out string? code) => $"OTP {code}",
                IcsInviteLens.LensId => "Invite",
                ScamCheckLens.LensId => $"Risk {msg.LocalScamScore}",
                NewsletterLens.LensId => "Newsletter",
                _ => eval.LensId
            });
        }
        return chips;
    }

    static IReadOnlyList<string> MergeBlockedImageUrls(IReadOnlyList<string> primary, IReadOnlyList<string> secondary) =>
        primary.Count == 0
            ? secondary
            : secondary.Count == 0
                ? primary
                : [.. primary.Concat(secondary).Distinct(StringComparer.OrdinalIgnoreCase)];

    static string FormatMessageHtml(string bodyText)
    {
        if (string.IsNullOrEmpty(bodyText))
            return string.Empty;

        if (HtmlTagRegex().IsMatch(bodyText))
            return bodyText;

        string encoded = WebUtility.HtmlEncode(bodyText)
            .Replace("\r\n", "<br />", StringComparison.Ordinal)
            .Replace("\n", "<br />", StringComparison.Ordinal);
        return $"<div style=\"white-space:normal;line-height:1.5\">{encoded}</div>";
    }

    static string ExtractDomain(string email)
    {
        int at = email.LastIndexOf('@');
        return at >= 0 && at + 1 < email.Length ? email[(at + 1)..].Trim().ToLowerInvariant() : string.Empty;
    }

    static Dictionary<string, string> ParseJsonFields(string jsonPayload)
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
