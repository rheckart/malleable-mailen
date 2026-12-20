using System.Net;
using System.Net.Http.Headers;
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

    public async Task<CalendarSyncResult> SyncCalendarsAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        using var calDoc = await GetJsonAsync(account, $"{_baseUrl}/users/me/calendarList", ct).ConfigureAwait(false);
        var calendars = new List<CalendarRecord>();
        if (calDoc.RootElement.TryGetProperty("items", out var calItems) && calItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in calItems.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString() ?? string.Empty;
                var name = item.TryGetProperty("summary", out var s) ? s.GetString() ?? id : id;
                var color = item.TryGetProperty("backgroundColor", out var c) ? c.GetString() : null;
                var primary = item.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True;
                var accessRole = item.TryGetProperty("accessRole", out var ar) ? ar.GetString() ?? "owner" : "owner";
                calendars.Add(new CalendarRecord(id, account.Id, name, color, primary, accessRole is "reader" or "freeBusyReader"));
            }
        }

        var events = new List<CalendarEventRecord>();
        var deletedIds = new List<string>();
        var nextCursor = cursor;

        foreach (var cal in calendars)
        {
            var url = $"{_baseUrl}/calendars/{Uri.EscapeDataString(cal.Id)}/events?singleEvents=false";
            if (!string.IsNullOrWhiteSpace(cursor))
                url += $"&syncToken={Uri.EscapeDataString(cursor)}";

            using var evDoc = await GetJsonAsync(account, url, ct).ConfigureAwait(false);
            if (evDoc.RootElement.TryGetProperty("nextSyncToken", out var nst) && nst.GetString() is { } tok)
                nextCursor = tok;

            if (evDoc.RootElement.TryGetProperty("items", out var evItems) && evItems.ValueKind == JsonValueKind.Array)
            {
                foreach (var ev in evItems.EnumerateArray())
                {
                    var id = ev.GetProperty("id").GetString() ?? string.Empty;
                    var status = ev.TryGetProperty("status", out var st) ? st.GetString() : "confirmed";
                    if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        deletedIds.Add(id);
                        continue;
                    }
                    events.Add(ParseGoogleEvent(ev, cal.Id));
                }
            }
        }

        return new CalendarSyncResult(account.Id, nextCursor, calendars, events, deletedIds, FullSync: string.IsNullOrWhiteSpace(cursor));
    }

    public async Task<CalendarEventRecord> UpsertEventAsync(AccountRecord account, CalendarEventRecord calendarEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        var body = new JsonObject
        {
            ["id"] = calendarEvent.Id,
            ["summary"] = calendarEvent.Title,
            ["start"] = calendarEvent.IsAllDay
                ? new JsonObject { ["date"] = calendarEvent.Start.ToString("yyyy-MM-dd") }
                : new JsonObject { ["dateTime"] = calendarEvent.Start.ToString("O") },
            ["end"] = calendarEvent.IsAllDay
                ? new JsonObject { ["date"] = calendarEvent.End.ToString("yyyy-MM-dd") }
                : new JsonObject { ["dateTime"] = calendarEvent.End.ToString("O") }
        };
        if (calendarEvent.AttendeeEmails.Count > 0)
        {
            var attendees = new JsonArray();
            foreach (var email in calendarEvent.AttendeeEmails)
                attendees.Add(new JsonObject { ["email"] = email });
            body["attendees"] = attendees;
        }

        var url = $"{_baseUrl}/calendars/{Uri.EscapeDataString(calendarEvent.CalendarId)}/events/{Uri.EscapeDataString(calendarEvent.Id)}";
        using var req = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        await ApplyBearerAsync(req, account, ct).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, json, "Google Calendar");

        using var doc = JsonDocument.Parse(json);
        return ParseGoogleEvent(doc.RootElement, calendarEvent.CalendarId);
    }

    public async Task DeleteEventAsync(AccountRecord account, string calendarId, string eventId, CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}";
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        await ApplyBearerAsync(req, account, ct).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Google Calendar");
    }

    private async Task<JsonDocument> GetJsonAsync(AccountRecord account, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        await ApplyBearerAsync(req, account, ct).ConfigureAwait(false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Google Calendar");
        return JsonDocument.Parse(body);
    }

    private async Task ApplyBearerAsync(HttpRequestMessage req, AccountRecord account, CancellationToken ct)
    {
        var token = await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.OAuthAccessTokenKeys(account.Id)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static CalendarEventRecord ParseGoogleEvent(JsonElement ev, string calendarId)
    {
        var id = ev.GetProperty("id").GetString() ?? string.Empty;
        var title = ev.TryGetProperty("summary", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        var (start, allDay) = ParseGoogleTime(ev.GetProperty("start"));
        var (end, _) = ParseGoogleTime(ev.GetProperty("end"));
        var attendees = new List<string>();
        if (ev.TryGetProperty("attendees", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                if (a.TryGetProperty("email", out var em) && em.GetString() is { } email)
                    attendees.Add(email);
            }
        }
        return new CalendarEventRecord(id, calendarId, title, start, end, attendees, allDay);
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
