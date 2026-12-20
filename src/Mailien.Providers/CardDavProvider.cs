using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed class CardDavProvider : IContactsProvider
{
    private static readonly XNamespace DavNs = "DAV:";
    private static readonly XNamespace CardDavNs = "urn:ietf:params:xml:ns:carddav";

    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;

    public string ProviderKind => "carddav";

    public CardDavProvider(HttpClient httpClient, ISecretStore secrets)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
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

        var baseUri = new Uri(endpointUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(baseUri))
            throw new ProviderRejectedException($"Unsafe CardDAV URL: {baseUri}");

        const string propfindBody = """
            <?xml version="1.0" encoding="utf-8" ?>
            <d:propfind xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
              <d:prop>
                <d:displayname />
                <d:resourcetype />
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
            throw ProviderHttpHelpers.ClassifyHttpError(pfResp.StatusCode, pfXml, "CardDAV");

        var books = ParseAddressBooks(pfXml, account.Id, baseUri, out var nextToken);
        var contacts = new List<ContactRecord>();

        foreach (var book in books)
        {
            var bookUri = new Uri(baseUri, book.Id);
            const string reportBody = """
                <?xml version="1.0" encoding="utf-8" ?>
                <card:addressbook-query xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
                  <d:prop>
                    <d:getetag />
                    <card:address-data />
                  </d:prop>
                </card:addressbook-query>
                """;

            using var rptReq = new HttpRequestMessage(new HttpMethod("REPORT"), bookUri)
            {
                Content = new StringContent(reportBody, Encoding.UTF8, "application/xml")
            };
            rptReq.Headers.Add("Depth", "1");
            await ApplyAuthAsync(rptReq, account, ct).ConfigureAwait(false);

            using var rptResp = await _http.SendAsync(rptReq, ct).ConfigureAwait(false);
            if (!rptResp.IsSuccessStatusCode)
                continue;

            var rptXml = await rptResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var doc = CalDavProvider.LoadXmlSafe(rptXml);
            foreach (var addrData in doc.Descendants(CardDavNs + "address-data"))
            {
                var vcf = addrData.Value;
                if (!string.IsNullOrWhiteSpace(vcf))
                    contacts.AddRange(VCardCodec.ParseContacts(vcf));
            }
        }

        return new ContactsSyncResult(account.Id, nextToken ?? cursor, books, contacts, [], FullSync: string.IsNullOrWhiteSpace(cursor));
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

        using var req = new HttpRequestMessage(HttpMethod.Put, contactUri)
        {
            Content = new StringContent(vcf, Encoding.UTF8, "text/vcard")
        };
        await ApplyAuthAsync(req, account, ct).ConfigureAwait(false);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "CardDAV");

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

        using var req = new HttpRequestMessage(HttpMethod.Delete, contactUri);
        await ApplyAuthAsync(req, account, ct).ConfigureAwait(false);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "CardDAV");
    }

    private async Task ApplyAuthAsync(HttpRequestMessage req, AccountRecord account, CancellationToken ct)
    {
        var token = await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.CardDavTokenKeys(account.Id)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return;
        }
        var pw = await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.CardDavPasswordKeys(account.Id)).ConfigureAwait(false)
                 ?? string.Empty;
        if (!string.IsNullOrEmpty(pw))
        {
            var user = string.IsNullOrWhiteSpace(account.Username) ? account.Email : account.Username;
            var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pw}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
        }
    }

    private static List<AddressBookRecord> ParseAddressBooks(string xml, string accountId, Uri baseUri, out string? syncToken)
    {
        syncToken = null;
        var doc = CalDavProvider.LoadXmlSafe(xml);
        var list = new List<AddressBookRecord>();
        var idx = 0;

        foreach (var resp in doc.Descendants(DavNs + "response"))
        {
            var href = resp.Element(DavNs + "href")?.Value?.Trim();
            if (string.IsNullOrEmpty(href))
                continue;
            var prop = resp.Descendants(DavNs + "prop").FirstOrDefault();
            var rt = prop?.Element(DavNs + "resourcetype");
            if (rt is null || rt.Element(CardDavNs + "addressbook") is null)
                continue;

            var name = prop?.Element(DavNs + "displayname")?.Value?.Trim();
            var tok = prop?.Element(DavNs + "sync-token")?.Value?.Trim();
            if (!string.IsNullOrEmpty(tok) && syncToken is null)
                syncToken = tok;

            list.Add(new AddressBookRecord(
                Id: new Uri(baseUri, href).ToString(),
                AccountId: accountId,
                Name: string.IsNullOrEmpty(name) ? "Contacts" : name,
                IsDefault: idx == 0,
                IsReadOnly: false));
            idx++;
        }
        return list;
    }
}
