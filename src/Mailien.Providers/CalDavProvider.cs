using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed class CalDavProvider : ICalendarProvider
{
    private static readonly XNamespace DavNs = "DAV:";
    private static readonly XNamespace CalDavNs = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace AppleCalNs = "http://apple.com/ns/ical/";

    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;

    public string ProviderKind => "caldav";

    public CalDavProvider(HttpClient httpClient, ISecretStore secrets)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    }

    public static string? ResolveEndpointUrl(AccountRecord account, string? overrideUrl = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!string.IsNullOrWhiteSpace(overrideUrl))
            return overrideUrl.Trim();

        if (!string.IsNullOrWhiteSpace(account.CalDavUrl))
            return account.CalDavUrl.Trim();

        if (AccountSecretKeys.IsFastmailAccount(account)
            && (string.IsNullOrWhiteSpace(account.ServerUrl) || AccountSecretKeys.IsJmapEndpointUrl(account.ServerUrl)))
        {
            return AccountSecretKeys.BuildFastmailCalDavUrl(account);
        }

        if (AccountSecretKeys.IsJmapEndpointUrl(account.ServerUrl))
            return null;

        return string.IsNullOrWhiteSpace(account.ServerUrl) ? null : account.ServerUrl.Trim();
    }

    public async Task<CalendarSyncResult> SyncCalendarsAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var endpointUrl = ResolveEndpointUrl(account);
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new ProviderRejectedException("CalDAV server URL is required.");

        var baseUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(baseUri))
            throw new ProviderRejectedException($"Unsafe CalDAV URL: {baseUri}");

        const string propfindBody = """
            <?xml version="1.0" encoding="utf-8" ?>
            <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:ic="http://apple.com/ns/ical/">
              <d:prop>
                <d:displayname />
                <d:resourcetype />
                <ic:calendar-color />
                <d:sync-token />
              </d:prop>
            </d:propfind>
            """;

        using var pfReq = new HttpRequestMessage(new HttpMethod("PROPFIND"), baseUri)
        {
            Content = new StringContent(propfindBody, Encoding.UTF8, "application/xml")
        };
        pfReq.Headers.Add("Depth", "1");
        await ApplyAuthAsync(pfReq, account, ct).ConfigureAwait(false);

        using var pfResp = await _http.SendAsync(pfReq, ct).ConfigureAwait(false);
        var pfXml = await pfResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!pfResp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(pfResp.StatusCode, pfXml, "CalDAV");

        var calendars = ParseCalendarsFromPropfind(pfXml, account.Id, baseUri, out var nextToken);
        var events = new List<CalendarEventRecord>();

        foreach (var cal in calendars)
        {
            var calUri = new Uri(baseUri, cal.Id);
            const string reportBody = """
                <?xml version="1.0" encoding="utf-8" ?>
                <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                  <d:prop>
                    <d:getetag />
                    <c:calendar-data />
                  </d:prop>
                  <c:filter>
                    <c:comp-filter name="VCALENDAR">
                      <c:comp-filter name="VEVENT" />
                    </c:comp-filter>
                  </c:filter>
                </c:calendar-query>
                """;

            using var rptReq = new HttpRequestMessage(new HttpMethod("REPORT"), calUri)
            {
                Content = new StringContent(reportBody, Encoding.UTF8, "application/xml")
            };
            rptReq.Headers.Add("Depth", "1");
            await ApplyAuthAsync(rptReq, account, ct).ConfigureAwait(false);

            using var rptResp = await _http.SendAsync(rptReq, ct).ConfigureAwait(false);
            if (!rptResp.IsSuccessStatusCode)
                continue;

            var rptXml = await rptResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var doc = LoadXmlSafe(rptXml);
            foreach (var calData in doc.Descendants(CalDavNs + "calendar-data"))
            {
                var ics = calData.Value;
                if (!string.IsNullOrWhiteSpace(ics))
                    events.AddRange(IcalCodec.ParseCalendarEvents(ics, cal.Id));
            }
        }

        return new CalendarSyncResult(
            AccountId: account.Id,
            NextCursor: nextToken ?? cursor,
            Calendars: calendars,
            Events: events,
            DeletedEventIds: [],
            FullSync: string.IsNullOrWhiteSpace(cursor));
    }

    public async Task<CalendarEventRecord> UpsertEventAsync(AccountRecord account, CalendarEventRecord calendarEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(calendarEvent);
        var endpointUrl = ResolveEndpointUrl(account);
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new ProviderRejectedException("CalDAV server URL is required.");

        var baseUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(baseUri))
            throw new ProviderRejectedException($"Unsafe CalDAV URL: {baseUri}");
        var calUri = new Uri(baseUri, calendarEvent.CalendarId.TrimEnd('/') + "/");
        var eventUri = new Uri(calUri, $"{Uri.EscapeDataString(calendarEvent.Id)}.ics");
        var ics = IcalCodec.SerializeCalendarEvent(calendarEvent);

        using var req = new HttpRequestMessage(HttpMethod.Put, eventUri)
        {
            Content = new StringContent(ics, Encoding.UTF8, "text/calendar")
        };
        await ApplyAuthAsync(req, account, ct).ConfigureAwait(false);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "CalDAV");

        return calendarEvent;
    }

    public async Task DeleteEventAsync(AccountRecord account, string calendarId, string eventId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var endpointUrl = ResolveEndpointUrl(account);
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new ProviderRejectedException("CalDAV server URL is required.");

        var baseUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(baseUri))
            throw new ProviderRejectedException($"Unsafe CalDAV URL: {baseUri}");
        var calUri = new Uri(baseUri, calendarId.TrimEnd('/') + "/");
        var eventUri = new Uri(calUri, $"{Uri.EscapeDataString(eventId)}.ics");

        using var req = new HttpRequestMessage(HttpMethod.Delete, eventUri);
        await ApplyAuthAsync(req, account, ct).ConfigureAwait(false);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "CalDAV");
    }

    private async Task ApplyAuthAsync(HttpRequestMessage req, AccountRecord account, CancellationToken ct)
    {
        var token = await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.CalDavTokenKeys(account.Id)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return;
        }
        var pw = await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.CalDavPasswordKeys(account.Id)).ConfigureAwait(false)
                 ?? string.Empty;
        if (!string.IsNullOrEmpty(pw))
        {
            var user = string.IsNullOrWhiteSpace(account.Username) ? account.Email : account.Username;
            var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pw}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
        }
    }

    private static List<CalendarRecord> ParseCalendarsFromPropfind(string xml, string accountId, Uri baseUri, out string? syncToken)
    {
        syncToken = null;
        var doc = LoadXmlSafe(xml);
        var list = new List<CalendarRecord>();
        var idx = 0;

        foreach (var resp in doc.Descendants(DavNs + "response"))
        {
            var href = resp.Element(DavNs + "href")?.Value?.Trim();
            if (string.IsNullOrEmpty(href))
                continue;
            var prop = resp.Descendants(DavNs + "prop").FirstOrDefault();
            if (prop is null)
                continue;

            var rt = prop.Element(DavNs + "resourcetype");
            if (rt is null || rt.Element(CalDavNs + "calendar") is null)
                continue;

            var name = prop.Element(DavNs + "displayname")?.Value?.Trim();
            var color = prop.Element(AppleCalNs + "calendar-color")?.Value?.Trim();
            var tok = prop.Element(DavNs + "sync-token")?.Value?.Trim();
            if (!string.IsNullOrEmpty(tok) && syncToken is null)
                syncToken = tok;

            var resolved = new Uri(baseUri, href).ToString();
            list.Add(new CalendarRecord(
                Id: resolved,
                AccountId: accountId,
                Name: string.IsNullOrEmpty(name) ? "Calendar" : name,
                Color: color,
                IsDefault: idx == 0,
                IsReadOnly: false));
            idx++;
        }
        return list;
    }

    internal static XDocument LoadXmlSafe(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };
        using var sr = new StringReader(xml);
        using var xr = XmlReader.Create(sr, settings);
        return XDocument.Load(xr);
    }
}
