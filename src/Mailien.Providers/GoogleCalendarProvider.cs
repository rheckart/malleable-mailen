using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed class GoogleCalendarProvider : ICalendarProvider
{
    public const string DefaultBaseUrl = "https://www.googleapis.com/calendar/v3";

    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly string _baseUrl;

    public string ProviderKind => "google_calendar";

    public GoogleCalendarProvider(HttpClient httpClient, ISecretStore secrets, string baseUrl = DefaultBaseUrl)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public static Dictionary<string, string> ParseCursorMap(string? cursor)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cursor))
            return map;

        var trimmed = cursor.Trim();
        if (!trimmed.StartsWith('{'))
            return map; // Legacy opaque single-calendar token: force clean full sync.

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt32() != 1)
                return map;
            if (!root.TryGetProperty("tokens", out var tokensEl) || tokensEl.ValueKind != JsonValueKind.Object)
                return map;

            foreach (var prop in tokensEl.EnumerateObject())
            {
                var token = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(prop.Name) && !string.IsNullOrWhiteSpace(token))
                    map[prop.Name] = token;
            }
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return map;
    }

    public static string SerializeCursorMap(IReadOnlyDictionary<string, string> tokens)
    {
        var obj = new JsonObject();
        foreach (var (calId, tok) in tokens.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(calId) && !string.IsNullOrWhiteSpace(tok))
                obj[calId] = tok;
        }
        return new JsonObject
        {
            ["v"] = 1,
            ["tokens"] = obj
        }.ToJsonString();
    }

    public async Task<CalendarSyncResult> SyncCalendarsAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var savedTokens = ParseCursorMap(cursor);
        var updatedTokens = new Dictionary<string, string>(StringComparer.Ordinal);

        var calendars = await FetchCalendarListAsync(account, ct).ConfigureAwait(false);
        var events = new List<CalendarEventRecord>();
        var deletedIds = new List<string>();
        var anyFullSync = savedTokens.Count == 0;

        foreach (var cal in calendars)
        {
            savedTokens.TryGetValue(cal.Id, out var calSyncToken);
            if (string.IsNullOrWhiteSpace(calSyncToken))
                anyFullSync = true;

            var (calEvents, calDeleted, nextToken, didFullSync) =
                await FetchCalendarEventsAsync(account, cal.Id, calSyncToken, ct).ConfigureAwait(false);
            if (didFullSync)
                anyFullSync = true;

            events.AddRange(calEvents);
            deletedIds.AddRange(calDeleted);
            if (!string.IsNullOrWhiteSpace(nextToken))
                updatedTokens[cal.Id] = nextToken;
        }

        var nextCursor = updatedTokens.Count > 0 ? SerializeCursorMap(updatedTokens) : null;
        return new CalendarSyncResult(account.Id, nextCursor, calendars, events, deletedIds, FullSync: anyFullSync);
    }

    private async Task<List<CalendarRecord>> FetchCalendarListAsync(AccountRecord account, CancellationToken ct)
    {
        var calendars = new List<CalendarRecord>();
        string? pageToken = null;

        do
        {
            var url = $"{_baseUrl}/users/me/calendarList";
            if (!string.IsNullOrWhiteSpace(pageToken))
                url += $"?pageToken={Uri.EscapeDataString(pageToken)}";

            using var calDoc = await GetJsonAsync(account, url, ct).ConfigureAwait(false);
            if (calDoc.RootElement.TryGetProperty("items", out var calItems) && calItems.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in calItems.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    var name = item.TryGetProperty("summaryOverride", out var so) && !string.IsNullOrWhiteSpace(so.GetString())
                        ? so.GetString()!
                        : item.TryGetProperty("summary", out var s) && !string.IsNullOrWhiteSpace(s.GetString())
                            ? s.GetString()!
                            : id;
                    var color = item.TryGetProperty("backgroundColor", out var c) ? c.GetString() : null;
                    var primary = item.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True;
                    var accessRole = item.TryGetProperty("accessRole", out var ar) ? ar.GetString() ?? "owner" : "owner";
                    var isVisible = !item.TryGetProperty("selected", out var sel) || sel.ValueKind != JsonValueKind.False;
                    calendars.Add(new CalendarRecord(id, account.Id, name, color, primary, accessRole is "reader" or "freeBusyReader", isVisible));
                }
            }

            pageToken = calDoc.RootElement.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
        }
        while (!string.IsNullOrWhiteSpace(pageToken));

        return calendars;
    }

    private async Task<(List<CalendarEventRecord> Events, List<string> DeletedIds, string? NextSyncToken, bool DidFullSync)>
        FetchCalendarEventsAsync(AccountRecord account, string calendarId, string? syncToken, CancellationToken ct)
    {
        var activeToken = string.IsNullOrWhiteSpace(syncToken) ? null : syncToken;
        var didFullSync = activeToken is null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var events = new List<CalendarEventRecord>();
            var deletedIds = new List<string>();
            string? pageToken = null;
            string? nextSyncToken = activeToken;
            var retryFullSync = false;

            do
            {
                var url = $"{_baseUrl}/calendars/{Uri.EscapeDataString(calendarId)}/events?singleEvents=false&maxResults=250";
                if (!string.IsNullOrWhiteSpace(activeToken))
                    url += $"&syncToken={Uri.EscapeDataString(activeToken)}";
                if (!string.IsNullOrWhiteSpace(pageToken))
                    url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

                using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
                    _http, _secrets, account, () => new HttpRequestMessage(HttpMethod.Get, url), "Google Calendar", ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Gone && !string.IsNullOrWhiteSpace(activeToken) && attempt == 0)
                {
                    activeToken = null;
                    didFullSync = true;
                    retryFullSync = true;
                    break;
                }

                if (!resp.IsSuccessStatusCode)
                    throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Google Calendar");

                using var evDoc = JsonDocument.Parse(body);
                if (evDoc.RootElement.TryGetProperty("items", out var evItems) && evItems.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ev in evItems.EnumerateArray())
                    {
                        var id = ev.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                        if (string.IsNullOrWhiteSpace(id))
                            continue;
                        var status = ev.TryGetProperty("status", out var st) ? st.GetString() : "confirmed";
                        if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
                        {
                            deletedIds.Add(CalendarEventIdScope.Scope(calendarId, id));
                            continue;
                        }
                        events.Add(ParseGoogleEvent(ev, calendarId));
                    }
                }

                if (evDoc.RootElement.TryGetProperty("nextSyncToken", out var nst) && nst.GetString() is { } tok && !string.IsNullOrWhiteSpace(tok))
                    nextSyncToken = tok;

                pageToken = evDoc.RootElement.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
            }
            while (!string.IsNullOrWhiteSpace(pageToken));

            if (retryFullSync)
                continue;

            return (events, deletedIds, nextSyncToken, didFullSync);
        }

        return ([], [], null, didFullSync);
    }

    public async Task<CalendarEventRecord> UpsertEventAsync(AccountRecord account, CalendarEventRecord calendarEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        var remoteId = CalendarEventIdScope.ExtractRemoteId(calendarEvent.CalendarId, calendarEvent.Id);
        var body = new JsonObject
        {
            ["id"] = remoteId,
            ["summary"] = calendarEvent.Title,
            ["start"] = calendarEvent.IsAllDay
                ? new JsonObject { ["date"] = calendarEvent.Start.ToString("yyyy-MM-dd") }
                : new JsonObject { ["dateTime"] = calendarEvent.Start.ToString("O") },
            ["end"] = calendarEvent.IsAllDay
                ? new JsonObject { ["date"] = calendarEvent.End.ToString("yyyy-MM-dd") }
                : new JsonObject { ["dateTime"] = calendarEvent.End.ToString("O") }
        };
        if (!string.IsNullOrWhiteSpace(calendarEvent.Location))
            body["location"] = calendarEvent.Location;
        if (!string.IsNullOrWhiteSpace(calendarEvent.Description))
            body["description"] = calendarEvent.Description;
        if (!string.IsNullOrWhiteSpace(calendarEvent.RRule))
        {
            var rrule = calendarEvent.RRule.Trim();
            if (!rrule.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                rrule = "RRULE:" + rrule;
            body["recurrence"] = new JsonArray(rrule);
        }
        if (calendarEvent.AttendeeEmails.Count > 0)
        {
            var attendees = new JsonArray();
            foreach (var email in calendarEvent.AttendeeEmails)
                attendees.Add(new JsonObject { ["email"] = email });
            body["attendees"] = attendees;
        }

        var payloadJson = body.ToJsonString();
        var url = $"{_baseUrl}/calendars/{Uri.EscapeDataString(calendarEvent.CalendarId)}/events/{Uri.EscapeDataString(remoteId)}";
        using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
            _http,
            _secrets,
            account,
            () => new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            },
            "Google Calendar",
            ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, json, "Google Calendar");

        using var doc = JsonDocument.Parse(json);
        return ParseGoogleEvent(doc.RootElement, calendarEvent.CalendarId);
    }

    public async Task DeleteEventAsync(AccountRecord account, string calendarId, string eventId, CancellationToken ct = default)
    {
        var remoteId = CalendarEventIdScope.ExtractRemoteId(calendarId, eventId);
        var url = $"{_baseUrl}/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(remoteId)}";
        using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
            _http, _secrets, account, () => new HttpRequestMessage(HttpMethod.Delete, url), "Google Calendar", ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Google Calendar");
    }

    private async Task<JsonDocument> GetJsonAsync(AccountRecord account, string url, CancellationToken ct)
    {
        using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
            _http, _secrets, account, () => new HttpRequestMessage(HttpMethod.Get, url), "Google Calendar", ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Google Calendar");
        return JsonDocument.Parse(body);
    }

    private static CalendarEventRecord ParseGoogleEvent(JsonElement ev, string calendarId)
    {
        var rawId = ev.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
        var id = CalendarEventIdScope.Scope(calendarId, rawId);
        var title = ev.TryGetProperty("summary", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        var location = ev.TryGetProperty("location", out var locEl) ? locEl.GetString() : null;
        var description = ev.TryGetProperty("description", out var descEl) ? descEl.GetString() : null;

        var (start, allDay) = ev.TryGetProperty("start", out var startEl)
            ? ParseGoogleTime(startEl)
            : (DateTimeOffset.UtcNow, false);
        var (end, _) = ev.TryGetProperty("end", out var endEl)
            ? ParseGoogleTime(endEl)
            : (allDay ? start.AddDays(1) : start.AddHours(1), allDay);

        string? rrule = null;
        if (ev.TryGetProperty("recurrence", out var recArr) && recArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in recArr.EnumerateArray())
            {
                var line = r.GetString()?.Trim();
                if (!string.IsNullOrEmpty(line) && line.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                {
                    rrule = line[6..].Trim();
                    break;
                }
            }
        }

        var attendees = new List<string>();
        if (ev.TryGetProperty("attendees", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                if (a.TryGetProperty("email", out var em) && em.GetString() is { } email)
                    attendees.Add(email);
            }
        }
        return new CalendarEventRecord(id, calendarId, title, start, end, attendees, allDay, location, description, rrule);
    }

    private static (DateTimeOffset Time, bool IsAllDay) ParseGoogleTime(JsonElement obj)
    {
        if (obj.TryGetProperty("dateTime", out var dt) && DateTimeOffset.TryParse(dt.GetString(), out var parsed))
            return (parsed, false);
        if (obj.TryGetProperty("date", out var d) && DateTimeOffset.TryParse(d.GetString(), out var parsedDate))
            return (parsedDate, true);
        return (DateTimeOffset.UtcNow, false);
    }
}
