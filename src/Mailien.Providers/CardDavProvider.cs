using System.Net;
using System.Text;
using System.Xml.Linq;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed class CardDavProvider : IContactsProvider
{
    private static readonly XNamespace DavNs = "DAV:";
    private static readonly XNamespace CardDavNs = "urn:ietf:params:xml:ns:carddav";

    private const string DiscoveryPropfindBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
          <d:prop>
            <d:current-user-principal />
            <card:addressbook-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string PrincipalPropfindBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
          <d:prop>
            <card:addressbook-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string AddressBooksPropfindBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
          <d:prop>
            <d:displayname />
            <d:resourcetype />
            <d:sync-token />
            <d:current-user-principal />
            <card:addressbook-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string AddressBookQueryReportBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <card:addressbook-query xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
          <d:prop>
            <d:getetag />
            <card:address-data />
          </d:prop>
        </card:addressbook-query>
        """;

    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly ILocalStore? _store;

    public string ProviderKind => "carddav";

    public CardDavProvider(HttpClient httpClient, ISecretStore secrets, ILocalStore? store = null)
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

        if (!string.IsNullOrWhiteSpace(account.CardDavUrl))
            return account.CardDavUrl.Trim();

        if (AccountSecretKeys.IsFastmailAccount(account)
            && (string.IsNullOrWhiteSpace(account.ServerUrl) || AccountSecretKeys.IsJmapEndpointUrl(account.ServerUrl)))
        {
            return AccountSecretKeys.BuildFastmailCardDavUrl(account);
        }

        if (AccountSecretKeys.IsJmapEndpointUrl(account.ServerUrl))
            return null;

        return string.IsNullOrWhiteSpace(account.ServerUrl) ? null : account.ServerUrl.Trim();
    }

    public async Task<ContactsSyncResult> SyncContactsAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var endpointUrl = ResolveEndpointUrl(account);
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new ProviderRejectedException("CardDAV server URL is required.");

        var rawUri = new Uri(endpointUrl, UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(rawUri))
            throw new ProviderRejectedException($"Unsafe CardDAV URL: {rawUri}");

        List<AddressBookRecord> books;
        string? nextToken = null;
        Uri baseUri;

        if (string.IsNullOrEmpty(rawUri.AbsolutePath) || rawUri.AbsolutePath == "/")
        {
            var homeUri = await DiscoverAddressBookHomeAsync(account, rawUri, ct).ConfigureAwait(false);
            var listResp = await SendDavAsync(account, homeUri, "PROPFIND", "1", AddressBooksPropfindBody, "application/xml", ct).ConfigureAwait(false);
            if (!listResp.IsSuccessStatusCode)
                throw ProviderHttpHelpers.ClassifyHttpError(listResp.StatusCode, listResp.Body, "CardDAV");
            baseUri = listResp.FinalUri;
            books = ParseAddressBooks(listResp.Body, account.Id, baseUri, out nextToken, out _, out _);
        }
        else
        {
            var startUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
            var pfResp = await SendDavAsync(account, startUri, "PROPFIND", "1", AddressBooksPropfindBody, "application/xml", ct).ConfigureAwait(false);
            if (!pfResp.IsSuccessStatusCode)
                throw ProviderHttpHelpers.ClassifyHttpError(pfResp.StatusCode, pfResp.Body, "CardDAV");
            baseUri = pfResp.FinalUri;
            books = ParseAddressBooks(pfResp.Body, account.Id, baseUri, out nextToken, out var homeHref, out var principalHref);

            if (books.Count == 0 && (!string.IsNullOrEmpty(homeHref) || !string.IsNullOrEmpty(principalHref)))
            {
                var homeUri = await ResolveAddressBookHomeFromDiscoveryAsync(account, baseUri, homeHref, principalHref, ct).ConfigureAwait(false);
                var listResp = await SendDavAsync(account, homeUri, "PROPFIND", "1", AddressBooksPropfindBody, "application/xml", ct).ConfigureAwait(false);
                if (!listResp.IsSuccessStatusCode)
                    throw ProviderHttpHelpers.ClassifyHttpError(listResp.StatusCode, listResp.Body, "CardDAV");
                baseUri = listResp.FinalUri;
                books = ParseAddressBooks(listResp.Body, account.Id, baseUri, out nextToken, out _, out _);
            }
        }

        var contacts = new List<ContactRecord>();
        foreach (var book in books)
        {
            var bookUri = new Uri(baseUri, book.Id);
            var rptResp = await SendDavAsync(account, bookUri, "REPORT", "1", AddressBookQueryReportBody, "application/xml", ct).ConfigureAwait(false);
            if (!rptResp.IsSuccessStatusCode)
                continue;

            var doc = CalDavProvider.LoadXmlSafe(rptResp.Body);
            foreach (var addrData in doc.Descendants(CardDavNs + "address-data"))
            {
                var vcf = addrData.Value;
                if (!string.IsNullOrWhiteSpace(vcf))
                    contacts.AddRange(VCardCodec.ParseContacts(vcf));
            }
        }

        return new ContactsSyncResult(account.Id, nextToken ?? cursor, books, contacts, [], FullSync: string.IsNullOrWhiteSpace(cursor));
    }

    private async Task<Uri> DiscoverAddressBookHomeAsync(AccountRecord account, Uri rootUri, CancellationToken ct)
    {
        var wellKnownUri = new Uri(rootUri, "/.well-known/carddav");
        var resp = await SendDavAsync(account, wellKnownUri, "PROPFIND", "0", DiscoveryPropfindBody, "application/xml", ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            resp = await SendDavAsync(account, new Uri(rootUri, "/"), "PROPFIND", "0", DiscoveryPropfindBody, "application/xml", ct).ConfigureAwait(false);
        }
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, resp.Body, "CardDAV");

        ExtractDiscoveryHrefs(resp.Body, out var homeHref, out var principalHref);
        return await ResolveAddressBookHomeFromDiscoveryAsync(account, resp.FinalUri, homeHref, principalHref, ct).ConfigureAwait(false);
    }

    private async Task<Uri> ResolveAddressBookHomeFromDiscoveryAsync(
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
                throw new ProviderRejectedException($"Unsafe CardDAV addressbook-home-set URL: {resolved}");
            return resolved;
        }

        if (string.IsNullOrEmpty(principalHref))
            throw new ProviderRejectedException("CardDAV discovery did not return current-user-principal or addressbook-home-set.");

        var principalUri = new Uri(finalUri, principalHref);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(principalUri))
            throw new ProviderRejectedException($"Unsafe CardDAV principal URL: {principalUri}");

        var pResp = await SendDavAsync(account, principalUri, "PROPFIND", "0", PrincipalPropfindBody, "application/xml", ct).ConfigureAwait(false);
        if (!pResp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(pResp.StatusCode, pResp.Body, "CardDAV");

        ExtractDiscoveryHrefs(pResp.Body, out var homeHref2, out _);
        if (string.IsNullOrEmpty(homeHref2))
            throw new ProviderRejectedException("CardDAV principal response missing addressbook-home-set.");

        var resolvedHome = new Uri(pResp.FinalUri, homeHref2);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(resolvedHome))
            throw new ProviderRejectedException($"Unsafe CardDAV addressbook-home-set URL: {resolvedHome}");
        return resolvedHome;
    }

    public async Task<ContactRecord> UpsertContactAsync(AccountRecord account, string addressBookId, ContactRecord contact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(contact);
        var endpointUrl = ResolveEndpointUrl(account);
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new ProviderRejectedException("CardDAV server URL is required.");

        var baseUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(baseUri))
            throw new ProviderRejectedException($"Unsafe CardDAV URL: {baseUri}");
        var bookUri = new Uri(baseUri, addressBookId.TrimEnd('/') + "/");
        var contactUri = new Uri(bookUri, $"{Uri.EscapeDataString(contact.Id)}.vcf");
        var vcf = VCardCodec.SerializeContact(contact, "4.0");

        var resp = await DavHttpHelper.SendWithRedirectsAndAuthRetryAsync(
            _http,
            _secrets,
            _store,
            account,
            contactUri,
            uri => new HttpRequestMessage(HttpMethod.Put, uri)
            {
                Content = new StringContent(vcf, Encoding.UTF8, "text/vcard")
            },
            AccountSecretKeys.CardDavTokenKeys(account.Id),
            AccountSecretKeys.CardDavPasswordKeys(account.Id),
            "CardDAV",
            ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, resp.Body, "CardDAV");

        return contact;
    }

    public async Task DeleteContactAsync(AccountRecord account, string addressBookId, string contactId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var endpointUrl = ResolveEndpointUrl(account);
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new ProviderRejectedException("CardDAV server URL is required.");

        var baseUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(baseUri))
            throw new ProviderRejectedException($"Unsafe CardDAV URL: {baseUri}");
        var bookUri = new Uri(baseUri, addressBookId.TrimEnd('/') + "/");
        var contactUri = new Uri(bookUri, $"{Uri.EscapeDataString(contactId)}.vcf");

        var resp = await DavHttpHelper.SendWithRedirectsAndAuthRetryAsync(
            _http,
            _secrets,
            _store,
            account,
            contactUri,
            uri => new HttpRequestMessage(HttpMethod.Delete, uri),
            AccountSecretKeys.CardDavTokenKeys(account.Id),
            AccountSecretKeys.CardDavPasswordKeys(account.Id),
            "CardDAV",
            ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, resp.Body, "CardDAV");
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
            AccountSecretKeys.CardDavTokenKeys(account.Id),
            AccountSecretKeys.CardDavPasswordKeys(account.Id),
            "CardDAV",
            ct);

    private static void ExtractDiscoveryHrefs(string xml, out string? homeHref, out string? principalHref)
    {
        homeHref = null;
        principalHref = null;
        var doc = CalDavProvider.LoadXmlSafe(xml);

        foreach (var resp in doc.Descendants(DavNs + "response"))
        {
            foreach (var prop in CalDavProvider.EnumerateOkProps(resp))
            {
                if (homeHref is null)
                {
                    var h = prop.Element(CardDavNs + "addressbook-home-set")?.Element(DavNs + "href")?.Value?.Trim();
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

    private static List<AddressBookRecord> ParseAddressBooks(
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
        var doc = CalDavProvider.LoadXmlSafe(xml);
        var list = new List<AddressBookRecord>();

        foreach (var resp in doc.Descendants(DavNs + "response"))
        {
            var href = resp.Element(DavNs + "href")?.Value?.Trim();
            string? name = null;
            bool isAddressBook = false;

            foreach (var prop in CalDavProvider.EnumerateOkProps(resp))
            {
                if (homeHref is null)
                {
                    var h = prop.Element(CardDavNs + "addressbook-home-set")?.Element(DavNs + "href")?.Value?.Trim();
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
                if (rt is not null && rt.Element(CardDavNs + "addressbook") is not null)
                    isAddressBook = true;

                var dn = prop.Element(DavNs + "displayname")?.Value?.Trim();
                if (!string.IsNullOrEmpty(dn))
                    name = dn;

                var tok = prop.Element(DavNs + "sync-token")?.Value?.Trim();
                if (!string.IsNullOrEmpty(tok) && syncToken is null)
                    syncToken = tok;
            }

            if (string.IsNullOrEmpty(href) || !isAddressBook)
                continue;

            list.Add(new AddressBookRecord(
                Id: new Uri(baseUri, href).ToString(),
                AccountId: accountId,
                Name: string.IsNullOrEmpty(name) ? "Contacts" : name,
                IsDefault: false,
                IsReadOnly: false));
        }

        if (list.Count > 0)
            list[0] = list[0] with { IsDefault = true };

        return list;
    }
}
