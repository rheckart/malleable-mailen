using System.Globalization;
using Mailien.Domain;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed class InMemoryUiDataAdapter : IMailienUiDataAdapter
{
    sealed class StoredMessage
    {
        public required string Id { get; init; }
        public required string AccountId { get; init; }
        public required string ThreadId { get; init; }
        public required EmailAddress From { get; init; }
        public required List<EmailAddress> To { get; init; }
        public required List<EmailAddress> Cc { get; init; }
        public required string Subject { get; init; }
        public required string Snippet { get; init; }
        public required string BodyText { get; init; }
        public required string RawHtml { get; init; }
        public required DateTimeOffset Date { get; init; }
        public bool IsRead { get; set; }
        public bool IsStarred { get; set; }
        public bool HasListUnsubscribe { get; init; }
        public string AuthResults { get; init; } = "spf=pass dkim=pass dmarc=pass";
        public HashSet<string> Labels { get; init; } = [with(StringComparer.OrdinalIgnoreCase)];
        public List<AttachmentRecord> Attachments { get; init; } = [];
        public List<string> LinkHosts { get; init; } = [];
        public int LocalScamScore { get; init; }
        public List<string> ScamFlags { get; init; } = [];
        public string? AiVerdict { get; init; }
        public double? AiConfidence { get; init; }
        public string? AiSummary { get; init; }
        public string? UserVerdict { get; set; }
        public bool SenderInContacts { get; init; }
    }

    readonly Lock gate = new();
    readonly List<StoredMessage> messages = [];
    readonly List<UiCalendarInfo> calendars = [];
    readonly List<UiCalendarEventView> events = [];
    bool deduplicateEvents;
    readonly List<UiContactView> contacts = [];
    readonly Dictionary<string, DomainIntelRecord> domainIntel = [with(StringComparer.OrdinalIgnoreCase)];
    readonly HashSet<string> remoteImageAllowedSenders = [with(StringComparer.OrdinalIgnoreCase)];
    readonly HashSet<string> trustedSenders = [with(StringComparer.OrdinalIgnoreCase)];
    readonly List<UiLensCardView> lensCards = [];
    readonly List<UiAnnotationRow> annotations = [];
    readonly List<UiSendIdentity> identities = [];
    readonly Dictionary<string, (UiComposeDraft Draft, DateTimeOffset UpdatedAt)> drafts = [with(StringComparer.Ordinal)];
    readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    int nextId = 100;

    public InMemoryUiDataAdapter() => Seed();

    public Task<IReadOnlyList<UiScopeItem>> GetScopesAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            var threads = BuildThreadSummaries();
            int CountUnread(string label) => threads.Where(t => t.Labels.Contains(label, StringComparer.OrdinalIgnoreCase)).Sum(t => t.UnreadCount);

            var scopes = new List<UiScopeItem>
            {
                new("inbox", "Mailboxes", "Inbox", "in:inbox", CountUnread("Inbox"), "inbox"),
                new("starred", "Mailboxes", "Starred", "starred:true", threads.Count(t => t.IsStarred && t.UnreadCount > 0), "star"),
                new("sent", "Mailboxes", "Sent", "in:sent", 0, "send"),
                new("archive", "Mailboxes", "Archive", "in:archive", 0, "archive"),
                new("trash", "Mailboxes", "Trash", "in:trash", 0, "trash"),
                new("lbl-outages", "Labels", "Outages", "label:Outages", CountUnread("Outages"), "tag"),
                new("lbl-github", "Labels", "GitHub", "label:GitHub", CountUnread("GitHub"), "tag"),
                new("lbl-receipts", "Labels", "PaperTrail", "label:PaperTrail", CountUnread("PaperTrail"), "tag"),
                new("lbl-feed", "Labels", "Feed", "label:Feed", CountUnread("Feed"), "tag"),
                new("lbl-screener", "Labels", "Screener", "label:Screener", CountUnread("Screener"), "tag"),
                new("lbl-scam", "Security", "Scam Review", "scam.score:>=25", threads.Count(t => t.LocalScamScore >= 25), "shield")
            };
            return Task.FromResult<IReadOnlyList<UiScopeItem>>(scopes);
        }
    }

    public Task<IReadOnlyList<UiThreadSummary>> QueryThreadsAsync(string query, string? sort = null, CancellationToken ct = default)
    {
        lock (gate)
        {
            var threads = BuildThreadSummaries()
                .Where(t => MatchesQuery(t, query))
                .ToList();

            var ordered = string.Equals(sort, "date_asc", StringComparison.OrdinalIgnoreCase)
                ? threads.OrderBy(t => t.LastMessageAt).ToList()
                : [.. threads.OrderByDescending(t => t.LastMessageAt)];

            return Task.FromResult<IReadOnlyList<UiThreadSummary>>(ordered);
        }
    }

    public Task<IReadOnlyList<UiMessageView>> GetThreadMessagesAsync(string threadId, bool allowRemoteImages = false, CancellationToken ct = default)
    {
        lock (gate)
        {
            var list = messages
                .Where(m => string.Equals(m.ThreadId, threadId, StringComparison.Ordinal))
                .OrderBy(m => m.Date)
                .Select(m =>
                {
                    bool allow = allowRemoteImages || remoteImageAllowedSenders.Contains(m.From.Email);
                    var (sanitized, hasBlocked, blockedUrls) = WidgetHelpers.BasicSanitizeHtml(m.RawHtml, allow);
                    return new UiMessageView(
                        m.Id, m.ThreadId, m.From, m.To, m.Cc, m.Subject, m.BodyText, sanitized,
                        m.Date, m.IsRead, m.IsStarred, m.HasListUnsubscribe, m.AuthResults,
                        hasBlocked, blockedUrls, m.Attachments, [.. m.Labels], m.LocalScamScore,
                        HasHtmlBody: !string.IsNullOrWhiteSpace(m.RawHtml),
                        RichHtmlDocument: !string.IsNullOrWhiteSpace(sanitized) ? sanitized : null,
                        AccountId: m.AccountId);
                })
                .ToList();

            return Task.FromResult<IReadOnlyList<UiMessageView>>(list);
        }
    }

    public Task<IReadOnlyList<UiLensCardView>> GetLensCardsAsync(
        string? threadId = null,
        IReadOnlyList<string>? namespaces = null,
        int limit = 20,
        CancellationToken ct = default)
    {
        lock (gate)
        {
            IEnumerable<UiLensCardView> cards = lensCards;
            if (!string.IsNullOrWhiteSpace(threadId))
                cards = cards.Where(c => string.Equals(c.ThreadId, threadId, StringComparison.Ordinal));
            if (namespaces is { Count: > 0 })
                cards = cards.Where(c => namespaces.Any(ns => string.Equals(c.Namespace, ns, StringComparison.OrdinalIgnoreCase)));

            return Task.FromResult<IReadOnlyList<UiLensCardView>>([.. cards.Take(Math.Max(1, limit))]);
        }
    }

    public Task<IReadOnlyList<UiCalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<UiCalendarInfo>>([.. calendars]);
        }
    }

    public Task SetCalendarVisibleAsync(string calendarId, bool isVisible, CancellationToken ct = default)
    {
        lock (gate)
        {
            int idx = calendars.FindIndex(c => string.Equals(c.Id, calendarId, StringComparison.Ordinal));
            if (idx >= 0)
                calendars[idx] = calendars[idx] with { IsVisible = isVisible };
            return Task.CompletedTask;
        }
    }

    public Task<bool> GetCalendarDeduplicateAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            return Task.FromResult(deduplicateEvents);
        }
    }

    public Task SetCalendarDeduplicateAsync(bool enabled, CancellationToken ct = default)
    {
        lock (gate)
        {
            deduplicateEvents = enabled;
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsAsync(string mode = "month", CancellationToken ct = default)
    {
        lock (gate)
        {
            var calById = calendars.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var visible = events
                .Where(e => !calById.TryGetValue(e.CalendarId, out var c) || c.IsVisible)
                .ToList();
            return Task.FromResult(CalendarViewHelper.ApplyDeduplication(visible, calById, filterDuplicates: false).Events);
        }
    }

    public Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsInRangeAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeHiddenCalendars = false,
        bool deduplicate = false,
        CancellationToken ct = default)
    {
        lock (gate)
        {
            var calById = calendars.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var filtered = events
                .Where(e => e.End >= start && e.Start <= end)
                .Where(e => includeHiddenCalendars || !calById.TryGetValue(e.CalendarId, out var c) || c.IsVisible)
                .ToList();
            return Task.FromResult(CalendarViewHelper.ApplyDeduplication(filtered, calById, deduplicate).Events);
        }
    }

    public Task<IReadOnlyList<UiContactView>> GetContactsAsync(string? query = null, string? group = null, CancellationToken ct = default)
    {
        lock (gate)
        {
            IEnumerable<UiContactView> q = contacts;
            if (!string.IsNullOrWhiteSpace(group))
                q = q.Where(c => c.Groups.Any(g => string.Equals(g, group, StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrWhiteSpace(query))
            {
                string term = query.Trim();
                q = q.Where(c =>
                    c.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    c.Emails.Any(e => e.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (c.Organization?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
            }
            return Task.FromResult<IReadOnlyList<UiContactView>>([.. q.OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)]);
        }
    }

    public Task<UiDossierView?> GetDossierAsync(string? senderEmail, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(senderEmail))
                return Task.FromResult<UiDossierView?>(null);

            var contactUi = contacts.FirstOrDefault(c => c.Emails.Any(e => string.Equals(e, senderEmail, StringComparison.OrdinalIgnoreCase)));
            var contactRec = contactUi is null
                ? null
                : new ContactRecord(contactUi.Id, contactUi.DisplayName, contactUi.Emails, contactUi.Groups);

            string domain = ExtractDomain(senderEmail);
            _ = domainIntel.TryGetValue(domain, out var intel);

            var recent = BuildThreadSummaries()
                .Where(t => string.Equals(t.SenderEmail, senderEmail, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(t => t.LastMessageAt)
                .Take(5)
                .ToList();

            var meetings = events
                .Where(e => e.AttendeeEmails.Any(a => string.Equals(a, senderEmail, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(e => e.Start)
                .Take(5)
                .ToList();

            string displayName = contactUi?.DisplayName ?? recent.FirstOrDefault()?.SenderName ?? senderEmail;
            int? latestScore = recent.Count > 0 ? recent.Max(t => t.LocalScamScore) : null;
            return Task.FromResult<UiDossierView?>(new UiDossierView(
                senderEmail, displayName, contactRec, intel, recent, meetings, latestScore));
        }
    }

    public Task<IReadOnlyList<UiAnnotationRow>> QueryAnnotationsAsync(
        string @namespace,
        string? query = null,
        string? sortBy = null,
        CancellationToken ct = default)
    {
        lock (gate)
        {
            var rows = annotations
                .Where(a => string.Equals(a.Namespace, @namespace, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(query))
            {
                string term = query.Trim();
                rows = rows.Where(a => a.Fields.Values.Any(v => v.Contains(term, StringComparison.OrdinalIgnoreCase)));
            }

            rows = !string.IsNullOrWhiteSpace(sortBy)
                ? rows.OrderBy(a => a.Fields.TryGetValue(sortBy, out string? val) ? val : string.Empty, StringComparer.OrdinalIgnoreCase)
                : rows.OrderByDescending(a => a.UpdatedAt);

            return Task.FromResult<IReadOnlyList<UiAnnotationRow>>([.. rows]);
        }
    }

    public Task<IReadOnlyList<UiScamAlertView>> GetScamAlertsAsync(int minScore = 25, bool includeTrusted = false, CancellationToken ct = default)
    {
        lock (gate)
        {
            var alerts = messages
                .Where(m => m.LocalScamScore >= minScore)
                .Where(m => includeTrusted || !trustedSenders.Contains(m.From.Email))
                .OrderByDescending(m => m.LocalScamScore)
                .Select(m =>
                {
                    string dom = ExtractDomain(m.From.Email);
                    int ageDays = domainIntel.TryGetValue(dom, out var intel) ? intel.AgeDays : -1;
                    return new UiScamAlertView(
                        m.Id, m.ThreadId, m.Subject, m.From.Name, m.From.Email,
                        m.LocalScamScore, ageDays, m.ScamFlags, m.AiVerdict, m.AiConfidence,
                        m.AiSummary, m.UserVerdict, trustedSenders.Contains(m.From.Email), m.Date);
                })
                .ToList();

            return Task.FromResult<IReadOnlyList<UiScamAlertView>>(alerts);
        }
    }

    public Task ApplyThreadActionAsync(string threadId, string action, string? value = null, CancellationToken ct = default) =>
        ApplyThreadsActionAsync([threadId], action, value, ct);

    public Task ApplyThreadsActionAsync(IReadOnlyList<string> threadIds, string action, string? value = null, CancellationToken ct = default)
    {
        if (threadIds is null || threadIds.Count == 0)
            return Task.CompletedTask;

        var targets = threadIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (targets.Count == 0)
            return Task.CompletedTask;

        lock (gate)
        {
            string normalized = action.ToLowerInvariant();
            string effectiveAction = normalized;
            if (normalized is "toggle_read" or "toggle_star")
            {
                var targetSet = new HashSet<string>(targets, StringComparer.Ordinal);
                var allMsgs = messages.Where(m => targetSet.Contains(m.ThreadId)).ToList();
                if (allMsgs.Count == 0)
                    return Task.CompletedTask;

                effectiveAction = normalized == "toggle_read"
                    ? (allMsgs.Any(static m => !m.IsRead) ? "mark_read" : "mark_unread")
                    : (allMsgs.Any(static m => !m.IsStarred) ? "star" : "unstar");
            }

            foreach (string threadId in targets)
            {
                var msgs = messages.Where(m => string.Equals(m.ThreadId, threadId, StringComparison.Ordinal)).ToList();
                if (msgs.Count == 0)
                    continue;

                switch (effectiveAction)
                {
                    case "archive":
                        foreach (var m in msgs) { _ = m.Labels.Remove("Inbox"); _ = m.Labels.Add("Archive"); }
                        break;
                    case "trash":
                        foreach (var m in msgs) { _ = m.Labels.Remove("Inbox"); _ = m.Labels.Add("Trash"); }
                        break;
                    case "purge":
                        _ = messages.RemoveAll(m => string.Equals(m.ThreadId, threadId, StringComparison.Ordinal));
                        break;
                    case "snooze":
                        int hours = 16;
                        if (int.TryParse(value, out int parsedHours) && parsedHours > 0)
                            hours = parsedHours;
                        foreach (var m in msgs) { _ = m.Labels.Remove("Inbox"); _ = m.Labels.Add("Snoozed"); }
                        _ = annotations.RemoveAll(a => string.Equals(a.ThreadId, threadId, StringComparison.Ordinal) && string.Equals(a.Namespace, "mailien.snooze", StringComparison.OrdinalIgnoreCase));
                        annotations.Add(new UiAnnotationRow(
                            EntityId: threadId,
                            ThreadId: threadId,
                            Namespace: "mailien.snooze",
                            UpdatedAt: DateTimeOffset.UtcNow,
                            Fields: new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["until"] = DateTimeOffset.UtcNow.AddHours(hours).ToString("O")
                            }));
                        break;
                    case "scam_check":
                        break;
                    case "mark_read":
                        foreach (var m in msgs) m.IsRead = true;
                        break;
                    case "mark_unread":
                        foreach (var m in msgs) m.IsRead = false;
                        break;
                    case "star":
                        foreach (var m in msgs) m.IsStarred = true;
                        break;
                    case "unstar":
                        foreach (var m in msgs) m.IsStarred = false;
                        break;
                    case "label":
                    case "add_label":
                        if (!string.IsNullOrWhiteSpace(value))
                            foreach (var m in msgs) _ = m.Labels.Add(value.Trim());
                        break;
                    case "remove_label":
                        if (!string.IsNullOrWhiteSpace(value))
                            foreach (var m in msgs) _ = m.Labels.Remove(value.Trim());
                        break;
                    default:
                        break;
                }
            }
            return Task.CompletedTask;
        }
    }

    public Task AllowRemoteImagesForSenderAsync(string senderEmail, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(senderEmail))
        {
            lock (gate)
            {
                _ = remoteImageAllowedSenders.Add(senderEmail.Trim());
            }
        }
        return Task.CompletedTask;
    }

    public Task SetScamVerdictAsync(string messageId, string verdict, CancellationToken ct = default)
    {
        lock (gate)
        {
            var msg = messages.FirstOrDefault(m => string.Equals(m.Id, messageId, StringComparison.Ordinal));
            if (msg is not null)
            {
                msg.UserVerdict = verdict;
                if (string.Equals(verdict, "safe", StringComparison.OrdinalIgnoreCase))
                    _ = trustedSenders.Add(msg.From.Email);
            }
            return Task.CompletedTask;
        }
    }

    public Task SendMessageAsync(UiComposeDraft draft, CancellationToken ct = default)
    {
        lock (gate)
        {
            string id = $"msg-sent-{++nextId}";
            string threadId = string.IsNullOrWhiteSpace(draft.ReplyToThreadId) ? $"th-sent-{nextId}" : draft.ReplyToThreadId!;
            var selectedIdentity = identities.FirstOrDefault(i =>
                (!string.IsNullOrWhiteSpace(draft.IdentityId) && string.Equals(i.IdentityId, draft.IdentityId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(draft.FromEmail) && string.Equals(i.Email, draft.FromEmail, StringComparison.OrdinalIgnoreCase)))
                ?? identities.FirstOrDefault(i => i.IsDefault)
                ?? identities.FirstOrDefault();

            string fromEmail = !string.IsNullOrWhiteSpace(draft.FromEmail) ? draft.FromEmail!.Trim() : selectedIdentity?.Email ?? "rob@example.org";
            string fromName = !string.IsNullOrWhiteSpace(draft.FromName) ? draft.FromName!.Trim() : selectedIdentity?.DisplayName ?? "Rob Vance";
            string accountId = !string.IsNullOrWhiteSpace(draft.AccountId) ? draft.AccountId! : selectedIdentity?.AccountId ?? "demo-acct";
            string bodyHtml = !string.IsNullOrWhiteSpace(draft.BodyHtml)
                ? draft.BodyHtml!
                : $"<p>{System.Net.WebUtility.HtmlEncode(draft.BodyText).Replace("\n", "<br/>", StringComparison.Ordinal)}</p>";
            string bodyText = !string.IsNullOrWhiteSpace(draft.BodyText)
                ? draft.BodyText
                : ComposeHtmlHelper.HtmlToPlainText(bodyHtml);
            var attachments = draft.Attachments?.Select((a, idx) => new AttachmentRecord(
                Id: a.ContentId ?? $"att-sent-{idx}",
                Filename: a.Filename,
                MimeType: a.MimeType,
                SizeBytes: a.SizeBytes,
                IsInline: a.IsInline)).ToList() ?? [];

            var msg = new StoredMessage
            {
                Id = id,
                AccountId = accountId,
                ThreadId = threadId,
                From = new EmailAddress(fromName, fromEmail),
                To = [.. ComposeHtmlHelper.ParseAddressList(draft.To)],
                Cc = [.. ComposeHtmlHelper.ParseAddressList(draft.Cc)],
                Subject = string.IsNullOrWhiteSpace(draft.Subject) ? "(No subject)" : draft.Subject,
                Snippet = ComposeHtmlHelper.BuildSnippet(bodyText, 100),
                BodyText = bodyText,
                RawHtml = bodyHtml,
                Date = DateTimeOffset.UtcNow,
                IsRead = true,
                Labels = new HashSet<string>(["Sent"], StringComparer.OrdinalIgnoreCase),
                Attachments = attachments,
                SenderInContacts = true
            };
            messages.Add(msg);
            if (!string.IsNullOrWhiteSpace(draft.DraftId))
                _ = drafts.Remove(draft.DraftId);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<UiSendIdentity>> GetSendIdentitiesAsync(CancellationToken ct = default)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<UiSendIdentity>>([.. identities]);
    }

    public Task<IReadOnlyList<UiDraftSummary>> GetDraftsAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            var list = drafts
                .OrderByDescending(kv => kv.Value.UpdatedAt)
                .Select(kv =>
                {
                    var d = kv.Value.Draft;
                    string text = !string.IsNullOrWhiteSpace(d.BodyText) ? d.BodyText : ComposeHtmlHelper.HtmlToPlainText(d.BodyHtml);
                    return new UiDraftSummary(
                        Id: kv.Key,
                        AccountId: d.AccountId ?? "demo-acct",
                        IdentityId: d.IdentityId,
                        To: d.To,
                        Subject: string.IsNullOrWhiteSpace(d.Subject) ? "(No subject)" : d.Subject,
                        Snippet: ComposeHtmlHelper.BuildSnippet(text, 80),
                        UpdatedAt: kv.Value.UpdatedAt,
                        AttachmentCount: d.Attachments?.Count ?? 0);
                })
                .ToList();
            return Task.FromResult<IReadOnlyList<UiDraftSummary>>(list);
        }
    }

    public Task<UiComposeDraft?> GetDraftAsync(string draftId, CancellationToken ct = default)
    {
        lock (gate)
            return Task.FromResult(drafts.TryGetValue(draftId, out var entry) ? entry.Draft with { DraftId = draftId } : null);
    }

    public Task<string> SaveDraftAsync(UiComposeDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (gate)
        {
            string id = string.IsNullOrWhiteSpace(draft.DraftId) ? $"draft-{++nextId}" : draft.DraftId!;
            drafts[id] = (draft with { DraftId = id }, DateTimeOffset.UtcNow);
            return Task.FromResult(id);
        }
    }

    public Task DeleteDraftAsync(string draftId, CancellationToken ct = default)
    {
        lock (gate)
            _ = drafts.Remove(draftId);
        return Task.CompletedTask;
    }

    public Task SaveContactAsync(UiContactView contact, CancellationToken ct = default)
    {
        lock (gate)
        {
            int idx = contacts.FindIndex(c => string.Equals(c.Id, contact.Id, StringComparison.Ordinal));
            if (idx >= 0)
                contacts[idx] = contact;
            else
                contacts.Add(contact with { Id = string.IsNullOrWhiteSpace(contact.Id) ? $"ct-{++nextId}" : contact.Id });
            return Task.CompletedTask;
        }
    }

    public Task SaveCalendarEventAsync(UiCalendarEventView calendarEvent, CancellationToken ct = default)
    {
        lock (gate)
        {
            string targetId = !string.IsNullOrWhiteSpace(calendarEvent.SourceEventId)
                ? calendarEvent.SourceEventId!
                : calendarEvent.Id;
            var cal = calendars.FirstOrDefault(c => string.Equals(c.Id, calendarEvent.CalendarId, StringComparison.Ordinal))
                      ?? calendars.FirstOrDefault(c => !c.IsReadOnly);
            var normalized = calendarEvent with
            {
                Id = string.IsNullOrWhiteSpace(targetId) ? $"ev-{++nextId}" : targetId,
                SourceEventId = string.IsNullOrWhiteSpace(targetId) ? null : targetId,
                CalendarId = cal?.Id ?? calendarEvent.CalendarId,
                CalendarName = cal?.Name ?? calendarEvent.CalendarName,
                CalendarColor = cal?.Color ?? calendarEvent.CalendarColor ?? CalendarViewHelper.SafeColor(null),
                IsReadOnly = cal?.IsReadOnly ?? calendarEvent.IsReadOnly
            };
            int idx = events.FindIndex(e => string.Equals(e.Id, normalized.Id, StringComparison.Ordinal));
            if (idx >= 0)
                events[idx] = normalized;
            else
                events.Add(normalized);
            return Task.CompletedTask;
        }
    }

    public Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default)
    {
        lock (gate)
        {
            _ = events.RemoveAll(e => string.Equals(e.Id, eventId, StringComparison.Ordinal)
                                   || string.Equals(e.SourceEventId, eventId, StringComparison.Ordinal));
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<SimulationEmail>> GetSimulationSampleAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            var me = new UserView("rob@example.org", "Rob Vance");
            var meetings = events
                .SelectMany(e => e.AttendeeEmails.Select(a => (a, e.Start, e.End)))
                .ToList();
            var cal = new CalendarView(meetings, now);

            var sample = messages.Select(m =>
            {
                string dom = ExtractDomain(m.From.Email);
                var intel = domainIntel.TryGetValue(dom, out var di)
                    ? new DomainIntelView(di.Domain, di.AgeDays, di.Registrar, di.HasMxRecord, di.HasWebRecord, di.EspHint)
                    : new DomainIntelView(dom, 365, "Unknown", true, true, "unknown");

                var msgView = new MessageView(
                    m.Id, m.ThreadId, m.Subject, m.BodyText, m.Snippet,
                    new EmailAddressView(m.From.Name, m.From.Email),
                    [.. m.To.Select(x => new EmailAddressView(x.Name, x.Email))],
                    [.. m.Cc.Select(x => new EmailAddressView(x.Name, x.Email))],
                    m.Date, m.IsRead, m.IsStarred, m.HasListUnsubscribe, m.AuthResults,
                    [.. m.Labels],
                    [.. m.Attachments.Select(a => new AttachmentView(a.Filename, a.MimeType, a.SizeBytes))],
                    [.. m.LinkHosts], m.LocalScamScore);

                var threadView = new ThreadView(m.ThreadId, m.Subject, 1, m.IsRead ? 0 : 1, m.IsStarred, [.. m.Labels]);
                var senderView = new SenderView(m.From.Email, m.From.Name, m.SenderInContacts, [], m.SenderInContacts);
                return new SimulationEmail(msgView, threadView, senderView, intel, cal, me);
            }).ToList();

            return Task.FromResult<IReadOnlyList<SimulationEmail>>(sample);
        }
    }

    public async Task<UiMailboxActionResult> ExecuteLensCardActionAsync(
        UiLensCardView card,
        string action,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken ct = default)
    {
        string? text = parameters is not null && parameters.TryGetValue("text", out object? raw)
            ? Convert.ToString(raw, CultureInfo.InvariantCulture)
            : null;

        switch (action.ToLowerInvariant())
        {
            case "copy":
            case "copy_code":
            case "copy_text":
                return new UiMailboxActionResult(true, $"Copied '{text ?? card.Badge}' to clipboard.", text ?? card.Badge);
            case "copy_and_trash":
                await ApplyThreadActionAsync(card.ThreadId, "trash", ct: ct);
                return new UiMailboxActionResult(true, $"Copied '{text ?? card.Badge}' and moved thread to Trash.", text ?? card.Badge);
            case "label":
                string? label = parameters is not null && parameters.TryGetValue("label", out object? l) ? Convert.ToString(l, CultureInfo.InvariantCulture) : "Tagged";
                await ApplyThreadActionAsync(card.ThreadId, "label", label, ct);
                return new UiMailboxActionResult(true, $"Labeled thread '{label}'.");
            default:
                return new UiMailboxActionResult(true, $"Ran lens action '{action}'.");
        }
    }

    List<UiThreadSummary> BuildThreadSummaries() => [.. messages
            .GroupBy(m => m.ThreadId, StringComparer.Ordinal)
            .Select(g =>
            {
                var latest = g.OrderByDescending(x => x.Date).First();
                var labels = g.SelectMany(x => x.Labels).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var chips = lensCards
                    .Where(c => string.Equals(c.ThreadId, g.Key, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(c.Badge))
                    .Select(c => c.Badge!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                return new UiThreadSummary(
                    Id: g.Key,
                    AccountId: latest.AccountId,
                    Subject: latest.Subject,
                    Snippet: latest.Snippet,
                    SenderName: latest.From.Name,
                    SenderEmail: latest.From.Email,
                    LastMessageAt: latest.Date,
                    MessageCount: g.Count(),
                    UnreadCount: g.Count(x => !x.IsRead),
                    IsStarred: g.Any(x => x.IsStarred),
                    HasAttachments: g.Any(x => x.Attachments.Count > 0),
                    HasListUnsubscribe: g.Any(x => x.HasListUnsubscribe),
                    SenderInContacts: latest.SenderInContacts,
                    LocalScamScore: g.Max(x => x.LocalScamScore),
                    Labels: labels,
                    Chips: chips);
            })];

    static bool MatchesQuery(UiThreadSummary thread, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var tokens = TokenizeQuery(query);
        foreach (string token in tokens)
        {
            if (token.Equals("OR", StringComparison.OrdinalIgnoreCase))
                continue;

            if (token.StartsWith("in:", StringComparison.OrdinalIgnoreCase))
            {
                string scope = UnquoteToken(token[3..]);
                if (!thread.Labels.Any(l => string.Equals(l, scope, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
            else if (token.StartsWith("label:", StringComparison.OrdinalIgnoreCase))
            {
                string lbl = UnquoteToken(token[6..]);
                if (!thread.Labels.Any(l => string.Equals(l, lbl, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
            else if (token.StartsWith("from:", StringComparison.OrdinalIgnoreCase))
            {
                string val = UnquoteToken(token[5..]);
                if (!thread.SenderEmail.Contains(val, StringComparison.OrdinalIgnoreCase) &&
                    !thread.SenderName.Contains(val, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            else if (token.Equals("unread:true", StringComparison.OrdinalIgnoreCase) && thread.UnreadCount == 0)
            {
                return false;
            }
            else if (token.Equals("unread:false", StringComparison.OrdinalIgnoreCase) && thread.UnreadCount > 0)
            {
                return false;
            }
            else if (token.Equals("starred:true", StringComparison.OrdinalIgnoreCase) && !thread.IsStarred)
            {
                return false;
            }
            else if (token.Equals("has:attachment", StringComparison.OrdinalIgnoreCase) && !thread.HasAttachments)
            {
                return false;
            }
            else if (token.Equals("has:unsubscribe", StringComparison.OrdinalIgnoreCase) && !thread.HasListUnsubscribe)
            {
                return false;
            }
            else if (token.Equals("has:unsubscribe:false", StringComparison.OrdinalIgnoreCase) && thread.HasListUnsubscribe)
            {
                return false;
            }
            else if (token.Equals("has:userlabels", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("has:user_labels", StringComparison.OrdinalIgnoreCase))
            {
                if (!thread.Labels.Any(UserLabelResolver.IsUserLabel))
                    return false;
            }
            else if (token.Equals("-has:userlabels", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("-has:user_labels", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("has:userlabels:false", StringComparison.OrdinalIgnoreCase))
            {
                if (thread.Labels.Any(UserLabelResolver.IsUserLabel))
                    return false;
            }
            else if (token.Equals("sender.in_contacts:true", StringComparison.OrdinalIgnoreCase) && !thread.SenderInContacts)
            {
                return false;
            }
            else if (token.Equals("sender.in_contacts:false", StringComparison.OrdinalIgnoreCase) && thread.SenderInContacts)
            {
                return false;
            }
            else if (token.StartsWith("scam.score:>=", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(token[13..], out int min) && thread.LocalScamScore < min)
                    return false;
            }
            else if (!token.Contains(':', StringComparison.Ordinal))
            {
                if (!thread.Subject.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !thread.Snippet.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !thread.SenderName.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !thread.SenderEmail.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }
        return true;
    }

    static List<string> TokenizeQuery(string query)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < query.Length; i++)
        {
            char ch = query[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                _ = current.Append(ch);
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    _ = current.Clear();
                }
            }
            else
            {
                _ = current.Append(ch);
            }
        }
        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    static string UnquoteToken(string raw) =>
        raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"' ? raw[1..^1] : raw;

    static string ExtractDomain(string email)
    {
        int at = email.LastIndexOf('@');
        return at >= 0 && at < email.Length - 1 ? email[(at + 1)..].Trim().ToLowerInvariant() : string.Empty;
    }

    void Seed()
    {
        identities.AddRange([
            new UiSendIdentity("demo-acct:id-main", "demo-acct", "id-main", "Rob Vance", "rob@example.org", "fastmail_jmap",
                SignatureHtml: "<p style=\"color:#6b7280;margin:0;\">Best,<br /><strong>Rob Vance</strong></p>", IsDefault: true),
            new UiSendIdentity("demo-northstar:id-work", "demo-northstar", "id-work", "Rob (Northstar)", "rob@northstar.dev", "gmail_oauth",
                SignatureHtml: "<p style=\"color:#6b7280;margin:0;\">Rob Vance — <em>Northstar Labs</em></p>", ReplyTo: "rob@example.org", IsDefault: false)
        ]);

        domainIntel["github.com"] = new("github.com", 6200, "MarkMonitor", true, true, "github");
        domainIntel["stripe.com"] = new("stripe.com", 5400, "MarkMonitor", true, true, "mailgun");
        domainIntel["pagerduty.com"] = new("pagerduty.com", 5100, "SafeNames", true, true, "sendgrid");
        domainIntel["acme-pay-verify.xyz"] = new("acme-pay-verify.xyz", 4, "Namecheap", true, false, "unknown");
        domainIntel["denseweek.io"] = new("denseweek.io", 1900, "Cloudflare", true, true, "postmark");
        domainIntel["northstar.dev"] = new("northstar.dev", 2400, "Cloudflare", true, true, "fastmail");

        contacts.AddRange([
            new("ct-1", "Elena Rostova", ["elena@northstar.dev"], ["Team", "Engineering"], "Northstar Labs", "Design systems lead"),
            new("ct-2", "GitHub Notifications", ["notifications@github.com"], ["Services", "Engineering"], "GitHub"),
            new("ct-3", "Stripe Receipts", ["receipts@stripe.com"], ["Finance"], "Stripe"),
            new("ct-4", "PagerDuty Alerts", ["alerts@pagerduty.com"], ["Ops", "Engineering"], "PagerDuty"),
            new("ct-5", "Marcus Chen", ["marcus@northstar.dev"], ["Team"], "Northstar Labs", "Staff backend engineer")
        ]);

        calendars.AddRange([
            new("cal-personal", "demo-acct", "rob@example.org", "Personal", "#7ab89d", IsDefault: true, IsReadOnly: false, IsVisible: true),
            new("cal-work", "demo-acct", "rob@example.org", "Work", "#60a5fa", IsDefault: false, IsReadOnly: false, IsVisible: true),
            new("cal-family", "demo-northstar", "rob@northstar.dev", "Family", "#f691b2", IsDefault: false, IsReadOnly: false, IsVisible: true),
            new("cal-holidays", "demo-northstar", "rob@northstar.dev", "US Holidays", "#c084fc", IsDefault: false, IsReadOnly: true, IsVisible: true)
        ]);

        var todayLocal = DateOnly.FromDateTime(DateTime.Now);
        var localTz = TimeZoneInfo.Local;
        DateTimeOffset LocalAt(int dayOffset, int hour, int minute = 0)
        {
            var dt = todayLocal.AddDays(dayOffset).ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified);
            return new DateTimeOffset(dt, localTz.GetUtcOffset(dt));
        }
        DateTimeOffset AllDayAt(int dayOffset) =>
            new(todayLocal.AddDays(dayOffset).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.Zero);

        events.AddRange([
            new("ev-1", "cal-work", "Work", "Mailien Spec Architecture Review", LocalAt(0, 9, 30), LocalAt(0, 10, 30), false,
                ["elena@northstar.dev", "marcus@northstar.dev"], "Zoom",
                Description: "Review CalendarPane multi-view layout and dedupe scoring.", CalendarColor: "#60a5fa", SourceEventId: "ev-1"),
            new("ev-sync-work", "cal-work", "Work", "Weekly Design Sync", LocalAt(0, 14, 0), LocalAt(0, 15, 0), false,
                ["elena@northstar.dev"], "Studio A",
                Description: "Cross-calendar sync review with design.", CalendarColor: "#60a5fa", IsRecurring: true, RRule: "FREQ=WEEKLY", SourceEventId: "ev-sync-work"),
            new("ev-sync-personal", "cal-personal", "Personal", "Weekly Design Sync", LocalAt(0, 14, 0), LocalAt(0, 15, 0), false,
                ["elena@northstar.dev"], "Studio A",
                Description: "Personal copy of Weekly Design Sync.", CalendarColor: "#7ab89d", IsRecurring: true, RRule: "FREQ=WEEKLY", SourceEventId: "ev-sync-personal"),
            new("ev-2", "cal-work", "Work", "Q1 Product Roadmap Review", LocalAt(1, 11, 0), LocalAt(1, 12, 0), false,
                ["elena@northstar.dev"], "Boardroom North",
                Description: "Quarterly planning and milestones.", CalendarColor: "#60a5fa", SourceEventId: "ev-2"),
            new("ev-3", "cal-personal", "Personal", "1:1 with Soren", LocalAt(2, 16, 0), LocalAt(2, 16, 45), false,
                ["marcus@northstar.dev"], "Meet",
                Description: "Sync on sync engine reliability.", CalendarColor: "#7ab89d", SourceEventId: "ev-3"),
            new("ev-all-day", "cal-family", "Family", "Nordic Open Source Summit", AllDayAt(1), AllDayAt(2), true,
                [], "Copenhagen / Stream",
                Description: "All-day conference talks.", CalendarColor: "#f691b2", SourceEventId: "ev-all-day"),
            new("ev-holiday", "cal-holidays", "US Holidays", "Winter Observance", AllDayAt(3), AllDayAt(4), true,
                [], null,
                Description: "Public holiday.", CalendarColor: "#c084fc", IsReadOnly: true, SourceEventId: "ev-holiday")
        ]);

        var otpLens = new LensSpec
        {
            Id = "otp-code",
            Name = "Verification Code",
            Description = "Extracts 4-8 digit one-time verification codes into a sticky card.",
            AnnotationNamespace = "mailien.otp",
            MatchQuery = "code OR verification OR OTP",
            RegexExtractors =
            [
                new RegexExtractorSpec
                {
                    Field = "code",
                    Source = "body",
                    Pattern = @"(?:code|OTP|pin|passcode)\s*(?:is|:)?\s*(\d{4,8})",
                    Group = 1,
                    ValueType = "string"
                }
            ],
            ListChipTemplate = "OTP {{code}}",
            Card = new CardTemplateSpec
            {
                Title = "Verification Code",
                Badge = "{{code}}",
                Severity = "info",
                Fields = [new CardFieldSpec { Label = "Code", Template = "{{code}}" }],
                Actions =
                [
                    new CardActionSpec { Label = "Copy code", Action = "copy_text", Params = new() { ["text"] = "{{code}}" } },
                    new CardActionSpec { Label = "Copy Code and Delete Email", Action = "copy_and_trash", Params = new() { ["text"] = "{{code}}" } }
                ]
            }
        };

        var invoiceLens = new LensSpec
        {
            Id = "invoice-extractor",
            Name = "Invoice & Receipt Extractor",
            Description = "Captures invoice number and USD total into the ledger table.",
            AnnotationNamespace = "finance.invoice",
            MatchQuery = "invoice OR receipt",
            RegexExtractors =
            [
                new RegexExtractorSpec { Field = "vendor", Source = "from", Pattern = "^([^<]+)", Group = 1, ValueType = "string" },
                new RegexExtractorSpec { Field = "invoiceNumber", Source = "subject", Pattern = @"(?:invoice|receipt)\s*#?([A-Za-z0-9-]+)", Group = 1, ValueType = "string" },
                new RegexExtractorSpec { Field = "amount", Source = "body", Pattern = @"\$(\d[\d,]*(?:\.\d{2})?)", Group = 1, ValueType = "number" }
            ],
            ListChipTemplate = "${{amount}}"
        };

        messages.AddRange([
            new StoredMessage
            {
                Id = "msg-otp-1", AccountId = "demo-acct", ThreadId = "th-otp-1",
                From = new("Northstar Auth", "auth@northstar.dev"),
                To = [new("Rob Vance", "rob@example.org")], Cc = [],
                Subject = "Your sign-in verification code",
                Snippet = "Your one-time verification code is 482910. Expires in 10 minutes.",
                BodyText = "Hello Rob,\n\nYour verification code is 482910.\nThis code expires in 10 minutes.\n",
                RawHtml = "<div style=\"font-family:sans-serif\"><p>Hello Rob,</p><p>Your verification code is <strong>482910</strong>.</p><p>This code expires in 10 minutes.</p></div>",
                Date = now.AddMinutes(-12), IsRead = false, IsStarred = true,
                Labels = new(["Inbox"], StringComparer.OrdinalIgnoreCase), SenderInContacts = true
            },
            new StoredMessage
            {
                Id = "msg-pd-1", AccountId = "demo-acct", ThreadId = "th-pd-1",
                From = new("PagerDuty", "alerts@pagerduty.com"),
                To = [new("Rob Vance", "rob@example.org")], Cc = [],
                Subject = "[Critical] OUTAGE: EU-West ingest latency spike",
                Snippet = "Incident #4419 triggered on ingest-api. p99 > 4.2s.",
                BodyText = "Critical alert: EU-West ingest API p99 latency exceeded 4.2s at 14:32 UTC.\nRunbook: https://pagerduty.com/incidents/4419",
                RawHtml = "<div style=\"font-family:sans-serif\"><h3 style=\"margin:0 0 8px\">Critical OUTAGE</h3><p>Incident <strong>#4419</strong> triggered on <code>ingest-api</code>. p99 &gt; 4.2s.</p><p><a href=\"https://pagerduty.com/incidents/4419\">Open Incident</a></p></div>",
                Date = now.AddMinutes(-34), IsRead = false, IsStarred = true,
                Labels = new(["Inbox", "Outages"], StringComparer.OrdinalIgnoreCase),
                LinkHosts = ["pagerduty.com"], SenderInContacts = true
            },
            new StoredMessage
            {
                Id = "msg-gh-1", AccountId = "demo-acct", ThreadId = "th-gh-1",
                From = new("Elena Rostova (GitHub)", "notifications@github.com"),
                To = [new("Rob Vance", "rob@example.org")], Cc = [],
                Subject = "[mailien/core] PR #218: Harden iframe sandbox defaults",
                Snippet = "Merged #218 into main by elena-r.",
                BodyText = "Merged #218 into main.\nAll 42 checks passed cleanly.\nView diff: https://github.com/mailien/core/pull/218",
                RawHtml = "<p><strong>Merged #218</strong> into <code>main</code>.</p><p>All 42 checks passed cleanly.</p><p><a href=\"https://github.com/mailien/core/pull/218\">View pull request</a></p>",
                Date = now.AddHours(-2), IsRead = true,
                Labels = new(["Inbox", "GitHub"], StringComparer.OrdinalIgnoreCase),
                LinkHosts = ["github.com"], SenderInContacts = true
            },
            new StoredMessage
            {
                Id = "msg-stripe-1", AccountId = "demo-acct", ThreadId = "th-stripe-1",
                From = new("Stripe Billing", "receipts@stripe.com"),
                To = [new("Rob Vance", "rob@example.org")], Cc = [],
                Subject = "Your Stripe receipt #INV-2026-0842",
                Snippet = "Receipt for Fastmail Hosting — total charged $18.00 USD.",
                BodyText = "Receipt #INV-2026-0842\nVendor: Stripe Billing\nTotal: $18.00 USD\nPaid on card ending 4242.",
                RawHtml = "<p>Receipt <strong>#INV-2026-0842</strong></p><p>Total charged: <strong>$18.00 USD</strong></p><img src=\"https://cdn.stripe.com/receipt-logo.png\" alt=\"Stripe\" />",
                Date = now.AddHours(-5), IsRead = false,
                Labels = new(["Inbox", "PaperTrail"], StringComparer.OrdinalIgnoreCase),
                Attachments = [new("att-inv-0842", "INV-2026-0842.pdf", "application/pdf", 84210)],
                LinkHosts = ["stripe.com"], SenderInContacts = true
            },
            new StoredMessage
            {
                Id = "msg-stripe-2", AccountId = "demo-acct", ThreadId = "th-stripe-2",
                From = new("Cloudflare Inc", "receipts@stripe.com"),
                To = [new("Rob Vance", "rob@example.org")], Cc = [],
                Subject = "Invoice #CF-99210 for domain & CDN",
                Snippet = "Monthly infrastructure invoice total: $142.50 USD.",
                BodyText = "Invoice #CF-99210\nAmount due: $142.50 USD\nPlan: Pro + R2 Storage.",
                RawHtml = "<p>Invoice <strong>#CF-99210</strong></p><p>Amount due: <strong>$142.50 USD</strong></p>",
                Date = now.AddDays(-1), IsRead = true,
                Labels = new(["Inbox", "PaperTrail", "Archive"], StringComparer.OrdinalIgnoreCase),
                LinkHosts = ["stripe.com"], SenderInContacts = true
            },
            new StoredMessage
            {
                Id = "msg-news-1", AccountId = "demo-acct", ThreadId = "th-news-1",
                From = new("Dense Week Digest", "editor@denseweek.io"),
                To = [new("Rob Vance", "rob@example.org")], Cc = [],
                Subject = "Issue #114: Local-first apps and malleable workspaces",
                Snippet = "A look at CRDT sync, sandboxed plugins, and fast native hosts.",
                BodyText = "Issue #114: Local-first apps and malleable workspaces.\nRead online: https://denseweek.io/114",
                RawHtml = "<h4>Issue #114</h4><p>A look at CRDT sync, sandboxed plugins, and fast native hosts.</p><img src=\"https://denseweek.io/hero.jpg\" alt=\"hero\" />",
                Date = now.AddHours(-7), IsRead = false, HasListUnsubscribe = true,
                Labels = new(["Inbox", "Feed"], StringComparer.OrdinalIgnoreCase),
                LinkHosts = ["denseweek.io"], SenderInContacts = false
            },
            new StoredMessage
            {
                Id = "msg-scam-1", AccountId = "demo-acct", ThreadId = "th-scam-1",
                From = new("Elena Rostova Payroll", "verify@acme-pay-verify.xyz"),
                To = [new("Rob Vance", "rob@example.org")], Cc = [],
                Subject = "Urgent: Wire verification archive attached",
                Snippet = "Please open the attached invoice.zip and confirm credentials immediately.",
                BodyText = "Urgent payroll update required within 2 hours. Open invoice.zip or sign in at https://acme-pay-verify.xyz/login",
                RawHtml = "<p>Urgent payroll update required within 2 hours. Sign in at <a href=\"https://acme-pay-verify.xyz/login\">https://acme-pay-verify.xyz/login</a>.</p>",
                Date = now.AddHours(-9), IsRead = false,
                AuthResults = "spf=fail dkim=none dmarc=fail",
                Labels = new(["Inbox", "Screener"], StringComparer.OrdinalIgnoreCase),
                Attachments = [new("att-scam-zip", "invoice.zip", "application/zip", 42100)],
                LinkHosts = ["acme-pay-verify.xyz"],
                LocalScamScore = 88,
                ScamFlags = ["domain_age_4_days", "display_name_lookalike:Elena Rostova", "spf_fail", "archive_attachment"],
                AiVerdict = "phishing",
                AiConfidence = 0.96,
                AiSummary = "Impersonates known contact Elena Rostova from a 4-day-old domain with failed SPF/DMARC and a ZIP attachment.",
                SenderInContacts = false
            }
        ]);

        lensCards.AddRange([
            new UiLensCardView(
                "otp-code", "mailien.otp", "th-otp-1", "msg-otp-1",
                "Verification Code", "Northstar Auth", "OTP 482910", "info",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["code"] = "482910" },
                otpLens.Card.Actions, otpLens),
            new UiLensCardView(
                "github-pr", "dev.github_pr", "th-gh-1", "msg-gh-1",
                "Pull Request #218", "mailien/core", "PR #218", "info",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["prNumber"] = "218", ["merged"] = "true" },
                [],
                new LensSpec { Id = "github-pr", Name = "GitHub PR Status", AnnotationNamespace = "dev.github_pr", MatchQuery = "from:github.com" }),
            new UiLensCardView(
                "invoice-extractor", "finance.invoice", "th-stripe-1", "msg-stripe-1",
                "Stripe Billing", "Invoice INV-2026-0842", "$18.00", "info",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["vendor"] = "Stripe Billing", ["invoiceNumber"] = "INV-2026-0842", ["amount"] = "18.00" },
                [], invoiceLens),
            new UiLensCardView(
                "scam-check", "mailien.scam", "th-scam-1", "msg-scam-1",
                "Phishing Alert", "acme-pay-verify.xyz (4d old)", "Risk 88", "danger",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["score"] = "88", ["verdict"] = "phishing", ["domainAgeDays"] = "4" },
                [],
                new LensSpec { Id = "scam-check", Name = "Scam Shield Check", AnnotationNamespace = "mailien.scam", MatchQuery = "scam.score:>=25" })
        ]);

        annotations.AddRange([
            new UiAnnotationRow("msg-stripe-1", "th-stripe-1", "finance.invoice", now.AddHours(-5),
                new Dictionary<string, string>(StringComparer.Ordinal) { ["vendor"] = "Stripe Billing", ["invoiceNumber"] = "INV-2026-0842", ["amount"] = "$18.00" }),
            new UiAnnotationRow("msg-stripe-2", "th-stripe-2", "finance.invoice", now.AddDays(-1),
                new Dictionary<string, string>(StringComparer.Ordinal) { ["vendor"] = "Cloudflare Inc", ["invoiceNumber"] = "CF-99210", ["amount"] = "$142.50" }),
            new UiAnnotationRow("msg-gh-1", "th-gh-1", "dev.github_pr", now.AddHours(-2),
                new Dictionary<string, string>(StringComparer.Ordinal) { ["prNumber"] = "218", ["merged"] = "true" })
        ]);
    }
}
