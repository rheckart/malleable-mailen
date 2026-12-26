using System.Net;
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

    private const string DiscoveryPropfindBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
          <d:prop>
            <d:current-user-principal />
            <c:calendar-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string PrincipalPropfindBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
          <d:prop>
            <c:calendar-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string CalendarsPropfindBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:ic="http://apple.com/ns/ical/">
          <d:prop>
            <d:displayname />
            <d:resourcetype />
            <ic:calendar-color />
            <d:sync-token />
            <c:supported-calendar-component-set />
            <d:current-user-privilege-set />
            <d:current-user-principal />
            <c:calendar-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string CalendarQueryReportBody = """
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

    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly ILocalStore? _store;

    public string ProviderKind => "caldav";

    public CalDavProvider(HttpClient httpClient, ISecretStore secrets, ILocalStore? store = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _store = store;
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

        var rawUri = new Uri(endpointUrl, UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(rawUri))
            throw new ProviderRejectedException($"Unsafe CalDAV URL: {rawUri}");

        List<CalendarRecord> calendars;
        string? nextToken = null;
        Uri baseUri;

        if (string.IsNullOrEmpty(rawUri.AbsolutePath) || rawUri.AbsolutePath == "/")
        {
            var homeUri = await DiscoverCalendarHomeAsync(account, rawUri, ct).ConfigureAwait(false);
            var listResp = await SendDavAsync(account, homeUri, "PROPFIND", "1", CalendarsPropfindBody, "application/xml", ct).ConfigureAwait(false);
            if (!listResp.IsSuccessStatusCode)
                throw ProviderHttpHelpers.ClassifyHttpError(listResp.StatusCode, listResp.Body, "CalDAV");
            baseUri = listResp.FinalUri;
            calendars = ParseCalendarsFromPropfind(listResp.Body, account.Id, baseUri, out nextToken, out _, out _);
        }
        else
        {
            var startUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
            var pfResp = await SendDavAsync(account, startUri, "PROPFIND", "1", CalendarsPropfindBody, "application/xml", ct).ConfigureAwait(false);
            if (!pfResp.IsSuccessStatusCode)
                throw ProviderHttpHelpers.ClassifyHttpError(pfResp.StatusCode, pfResp.Body, "CalDAV");
            baseUri = pfResp.FinalUri;
            calendars = ParseCalendarsFromPropfind(pfResp.Body, account.Id, baseUri, out nextToken, out var homeHref, out var principalHref);

            if (calendars.Count == 0 && (!string.IsNullOrEmpty(homeHref) || !string.IsNullOrEmpty(principalHref)))
            {
                var homeUri = await ResolveCalendarHomeFromDiscoveryAsync(account, baseUri, homeHref, principalHref, ct).ConfigureAwait(false);
                var listResp = await SendDavAsync(account, homeUri, "PROPFIND", "1", CalendarsPropfindBody, "application/xml", ct).ConfigureAwait(false);
                if (!listResp.IsSuccessStatusCode)
                    throw ProviderHttpHelpers.ClassifyHttpError(listResp.StatusCode, listResp.Body, "CalDAV");
                baseUri = listResp.FinalUri;
                calendars = ParseCalendarsFromPropfind(listResp.Body, account.Id, baseUri, out nextToken, out _, out _);
            }
        }

        var events = new List<CalendarEventRecord>();
        foreach (var cal in calendars)
        {
            var calUri = new Uri(baseUri, cal.Id);
            var rptResp = await SendDavAsync(account, calUri, "REPORT", "1", CalendarQueryReportBody, "application/xml", ct).ConfigureAwait(false);
            if (!rptResp.IsSuccessStatusCode)
                continue;

            var doc = LoadXmlSafe(rptResp.Body);
            foreach (var calData in doc.Descendants(CalDavNs + "calendar-data"))
            {
                var ics = calData.Value;
                if (!string.IsNullOrWhiteSpace(ics))
                {
                    foreach (var parsed in IcalCodec.ParseCalendarEvents(ics, cal.Id))
                        events.Add(parsed with { Id = CalendarEventIdScope.Scope(cal.Id, parsed.Id) });
                }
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

    private async Task<Uri> DiscoverCalendarHomeAsync(AccountRecord account, Uri rootUri, CancellationToken ct)
    {
        var wellKnownUri = new Uri(rootUri, "/.well-known/caldav");
        var resp = await SendDavAsync(account, wellKnownUri, "PROPFIND", "0", DiscoveryPropfindBody, "application/xml", ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            resp = await SendDavAsync(account, new Uri(rootUri, "/"), "PROPFIND", "0", DiscoveryPropfindBody, "application/xml", ct).ConfigureAwait(false);
        }
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, resp.Body, "CalDAV");

        ExtractDiscoveryHrefs(resp.Body, out var homeHref, out var principalHref);
        return await ResolveCalendarHomeFromDiscoveryAsync(account, resp.FinalUri, homeHref, principalHref, ct).ConfigureAwait(false);
    }

    private async Task<Uri> ResolveCalendarHomeFromDiscoveryAsync(
        AccountRecord account,
        Uri finalUri,
        string? homeHref,
        string? principalHref,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(homeHref))
        {
            var resolved = new Uri(finalUri, homeHref);
            if (!ProviderHttpHelpers.IsSafeEndpointUrl(resolved))
                throw new ProviderRejectedException($"Unsafe CalDAV calendar-home-set URL: {resolved}");
            return resolved;
        }

        if (string.IsNullOrEmpty(principalHref))
            throw new ProviderRejectedException("CalDAV discovery did not return current-user-principal or calendar-home-set.");

        var principalUri = new Uri(finalUri, principalHref);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(principalUri))
            throw new ProviderRejectedException($"Unsafe CalDAV principal URL: {principalUri}");

        var pResp = await SendDavAsync(account, principalUri, "PROPFIND", "0", PrincipalPropfindBody, "application/xml", ct).ConfigureAwait(false);
        if (!pResp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(pResp.StatusCode, pResp.Body, "CalDAV");

        ExtractDiscoveryHrefs(pResp.Body, out var homeHref2, out _);
        if (string.IsNullOrEmpty(homeHref2))
            throw new ProviderRejectedException("CalDAV principal response missing calendar-home-set.");

        var resolvedHome = new Uri(pResp.FinalUri, homeHref2);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(resolvedHome))
            throw new ProviderRejectedException($"Unsafe CalDAV calendar-home-set URL: {resolvedHome}");
        return resolvedHome;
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
        var remoteId = CalendarEventIdScope.ExtractRemoteId(calendarEvent.CalendarId, calendarEvent.Id);
        var calUri = new Uri(baseUri, calendarEvent.CalendarId.TrimEnd('/') + "/");
        var eventUri = new Uri(calUri, $"{Uri.EscapeDataString(remoteId)}.ics");
        var ics = IcalCodec.SerializeCalendarEvent(
            calendarEvent with { Id = remoteId },
            rrule: calendarEvent.RRule,
            description: calendarEvent.Description,
            location: calendarEvent.Location);

        var resp = await DavHttpHelper.SendWithRedirectsAndAuthRetryAsync(
            _http,
            _secrets,
            _store,
            account,
            eventUri,
            uri => new HttpRequestMessage(HttpMethod.Put, uri)
            {
                Content = new StringContent(ics, Encoding.UTF8, "text/calendar")
            },
            AccountSecretKeys.CalDavTokenKeys(account.Id),
            AccountSecretKeys.CalDavPasswordKeys(account.Id),
            "CalDAV",
            ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, resp.Body, "CalDAV");

        return calendarEvent with { Id = CalendarEventIdScope.Scope(calendarEvent.CalendarId, remoteId) };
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
        var remoteId = CalendarEventIdScope.ExtractRemoteId(calendarId, eventId);
        var calUri = new Uri(baseUri, calendarId.TrimEnd('/') + "/");
        var eventUri = new Uri(calUri, $"{Uri.EscapeDataString(remoteId)}.ics");

        var resp = await DavHttpHelper.SendWithRedirectsAndAuthRetryAsync(
            _http,
            _secrets,
            _store,
            account,
            eventUri,
            uri => new HttpRequestMessage(HttpMethod.Delete, uri),
            AccountSecretKeys.CalDavTokenKeys(account.Id),
            AccountSecretKeys.CalDavPasswordKeys(account.Id),
            "CalDAV",
            ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, resp.Body, "CalDAV");
    }

    private Task<DavHttpResponse> SendDavAsync(
        AccountRecord account,
        Uri uri,
        string method,
        string depth,
        string body,
        string contentType,
        CancellationToken ct) =>
        DavHttpHelper.SendWithRedirectsAndAuthRetryAsync(
            _http,
            _secrets,
            _store,
            account,
            uri,
            target =>
            {
                var req = new HttpRequestMessage(new HttpMethod(method), target)
                {
                    Content = new StringContent(body, Encoding.UTF8, contentType)
                };
                if (!string.IsNullOrEmpty(depth))
                    req.Headers.Add("Depth", depth);
                return req;
            },
            AccountSecretKeys.CalDavTokenKeys(account.Id),
            AccountSecretKeys.CalDavPasswordKeys(account.Id),
            "CalDAV",
            ct);

    private static void ExtractDiscoveryHrefs(string xml, out string? homeHref, out string? principalHref)
    {
        homeHref = null;
        principalHref = null;
        var doc = LoadXmlSafe(xml);

        foreach (var resp in doc.Descendants(DavNs + "response"))
        {
            foreach (var prop in EnumerateOkProps(resp))
            {
                if (homeHref is null)
                {
                    var h = prop.Element(CalDavNs + "calendar-home-set")?.Element(DavNs + "href")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(h))
                        homeHref = h;
                }
                if (principalHref is null)
                {
                    var p = prop.Element(DavNs + "current-user-principal")?.Element(DavNs + "href")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(p))
                        principalHref = p;
                }
            }
        }
    }

    private static List<CalendarRecord> ParseCalendarsFromPropfind(
        string xml,
        string accountId,
        Uri baseUri,
        out string? syncToken,
        out string? homeHref,
        out string? principalHref)
    {
        syncToken = null;
        homeHref = null;
        principalHref = null;
        var doc = LoadXmlSafe(xml);
        var list = new List<CalendarRecord>();

        foreach (var resp in doc.Descendants(DavNs + "response"))
        {
            var href = resp.Element(DavNs + "href")?.Value?.Trim();
            string? name = null;
            string? color = null;
            bool isCalendar = false;
            bool hasCompSet = false;
            bool supportsVevent = false;
            bool hasPrivSet = false;
            bool hasWritePriv = false;

            foreach (var prop in EnumerateOkProps(resp))
            {
                if (homeHref is null)
                {
                    var h = prop.Element(CalDavNs + "calendar-home-set")?.Element(DavNs + "href")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(h))
                        homeHref = h;
                }
                if (principalHref is null)
                {
                    var p = prop.Element(DavNs + "current-user-principal")?.Element(DavNs + "href")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(p))
                        principalHref = p;
                }

                var rt = prop.Element(DavNs + "resourcetype");
                if (rt is not null && rt.Element(CalDavNs + "calendar") is not null)
                    isCalendar = true;

                var dn = prop.Element(DavNs + "displayname")?.Value?.Trim();
                if (!string.IsNullOrEmpty(dn))
                    name = dn;

                var rawColor = prop.Element(AppleCalNs + "calendar-color")?.Value?.Trim();
                if (!string.IsNullOrEmpty(rawColor))
                    color = DavHttpHelper.NormalizeCalDavColor(rawColor);

                var tok = prop.Element(DavNs + "sync-token")?.Value?.Trim();
                if (!string.IsNullOrEmpty(tok) && syncToken is null)
                    syncToken = tok;

                var compSet = prop.Element(CalDavNs + "supported-calendar-component-set");
                if (compSet is not null)
                {
                    hasCompSet = true;
                    if (compSet.Elements(CalDavNs + "comp")
                        .Any(e => string.Equals(e.Attribute("name")?.Value?.Trim(), "VEVENT", StringComparison.OrdinalIgnoreCase)))
                    {
                        supportsVevent = true;
                    }
                }

                var privSet = prop.Element(DavNs + "current-user-privilege-set");
                if (privSet is not null)
                {
                    hasPrivSet = true;
                    foreach (var priv in privSet.Elements(DavNs + "privilege"))
                    {
                        if (priv.Element(DavNs + "write") is not null
                            || priv.Element(DavNs + "write-content") is not null
                            || priv.Element(DavNs + "all") is not null)
                        {
                            hasWritePriv = true;
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(href) || !isCalendar)
                continue;
            if (hasCompSet && !supportsVevent)
                continue;

            var resolved = new Uri(baseUri, href).ToString();
            var isReadOnly = hasPrivSet && !hasWritePriv;
            list.Add(new CalendarRecord(
                Id: resolved,
                AccountId: accountId,
                Name: string.IsNullOrEmpty(name) ? "Calendar" : name,
                Color: color,
                IsDefault: false,
                IsReadOnly: isReadOnly));
        }

        if (list.Count > 0)
        {
            var defaultIdx = list.FindIndex(c => !c.IsReadOnly);
            if (defaultIdx < 0)
                defaultIdx = 0;
            list[defaultIdx] = list[defaultIdx] with { IsDefault = true };
        }

        return list;
    }

    internal static IEnumerable<XElement> EnumerateOkProps(XElement response)
    {
        var propstats = response.Elements(DavNs + "propstat").ToList();
        if (propstats.Count == 0)
            yield break;

        foreach (var ps in propstats)
        {
            var statusText = ps.Element(DavNs + "status")?.Value?.Trim();
            if (!string.IsNullOrEmpty(statusText)
                && !statusText.Contains(" 200 ", StringComparison.Ordinal)
                && !statusText.EndsWith(" 200", StringComparison.Ordinal)
                && !statusText.StartsWith("200", StringComparison.Ordinal))
            {
                continue;
            }
            var prop = ps.Element(DavNs + "prop");
            if (prop is not null)
                yield return prop;
        }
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
