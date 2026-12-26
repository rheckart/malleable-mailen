using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed class GoogleContactsProvider : IContactsProvider
{
    public const string DefaultBaseUrl = "https://people.googleapis.com/v1";

    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly string _baseUrl;

    public string ProviderKind => "google_contacts";

    public GoogleContactsProvider(HttpClient httpClient, ISecretStore secrets, string baseUrl = DefaultBaseUrl)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public async Task<ContactsSyncResult> SyncContactsAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        var defaultBook = new AddressBookRecord($"google:{account.Id}:contacts", account.Id, "Google Contacts", IsDefault: true, IsReadOnly: false);
        var activeCursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        var didFullSync = activeCursor is null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var contacts = new List<ContactRecord>();
            var deletedIds = new List<string>();
            string? pageToken = null;
            var nextCursor = activeCursor;
            var retryFullSync = false;

            do
            {
                var url = $"{_baseUrl}/people/me/connections?personFields=names,emailAddresses,memberships&pageSize=200&requestSyncToken=true";
                if (!string.IsNullOrWhiteSpace(activeCursor))
                    url += $"&syncToken={Uri.EscapeDataString(activeCursor)}";
                if (!string.IsNullOrWhiteSpace(pageToken))
                    url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

                using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
                    _http, _secrets, account, () => new HttpRequestMessage(HttpMethod.Get, url), "Google Contacts", ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Gone && !string.IsNullOrWhiteSpace(activeCursor) && attempt == 0)
                {
                    activeCursor = null;
                    didFullSync = true;
                    retryFullSync = true;
                    break;
                }

                if (!resp.IsSuccessStatusCode)
                    throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Google Contacts");

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("nextSyncToken", out var nst) && nst.GetString() is { } tok && !string.IsNullOrWhiteSpace(tok))
                    nextCursor = tok;

                if (doc.RootElement.TryGetProperty("connections", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var person in arr.EnumerateArray())
                    {
                        var id = person.TryGetProperty("resourceName", out var rn) ? rn.GetString() ?? string.Empty : string.Empty;
                        if (person.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("deleted", out var del) && del.ValueKind == JsonValueKind.True)
                        {
                            deletedIds.Add(id);
                            continue;
                        }
                        contacts.Add(ParsePerson(person));
                    }
                }

                pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
            }
            while (!string.IsNullOrWhiteSpace(pageToken));

            if (retryFullSync)
                continue;

            return new ContactsSyncResult(account.Id, nextCursor, [defaultBook], contacts, deletedIds, FullSync: didFullSync);
        }

        return new ContactsSyncResult(account.Id, null, [defaultBook], [], [], FullSync: true);
    }

    public async Task<ContactRecord> UpsertContactAsync(AccountRecord account, string addressBookId, ContactRecord contact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        var nameParts = contact.DisplayName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var payload = new JsonObject
        {
            ["names"] = new JsonArray
            {
                new JsonObject
                {
                    ["displayName"] = contact.DisplayName,
                    ["givenName"] = nameParts.Length > 0 ? nameParts[0] : contact.DisplayName,
                    ["familyName"] = nameParts.Length > 1 ? nameParts[1] : string.Empty
                }
            },
            ["emailAddresses"] = new JsonArray(contact.Emails.Select(e => (JsonNode)new JsonObject { ["value"] = e }).ToArray())
        };

        var payloadJson = payload.ToJsonString();
        var url = contact.Id.StartsWith("people/", StringComparison.Ordinal)
            ? $"{_baseUrl}/{contact.Id}:updateContact?updatePersonFields=names,emailAddresses"
            : $"{_baseUrl}/people:createContact";
        var method = contact.Id.StartsWith("people/", StringComparison.Ordinal) ? new HttpMethod("PATCH") : HttpMethod.Post;

        using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
            _http,
            _secrets,
            account,
            () => new HttpRequestMessage(method, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            },
            "Google Contacts",
            ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, json, "Google Contacts");

        using var doc = JsonDocument.Parse(json);
        return ParsePerson(doc.RootElement);
    }

    public async Task DeleteContactAsync(AccountRecord account, string addressBookId, string contactId, CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/{contactId}:deleteContact";
        using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
            _http, _secrets, account, () => new HttpRequestMessage(HttpMethod.Delete, url), "Google Contacts", ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Google Contacts");
    }

    private static ContactRecord ParsePerson(JsonElement person)
    {
        var id = person.TryGetProperty("resourceName", out var rn) ? rn.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        var displayName = string.Empty;
        if (person.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array)
        {
            foreach (var n in names.EnumerateArray())
            {
                if (n.TryGetProperty("displayName", out var dn) && !string.IsNullOrWhiteSpace(dn.GetString()))
                {
                    displayName = dn.GetString()!;
                    break;
                }
            }
        }

        var emails = new List<string>();
        if (person.TryGetProperty("emailAddresses", out var emailArr) && emailArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in emailArr.EnumerateArray())
            {
                if (e.TryGetProperty("value", out var v) && !string.IsNullOrWhiteSpace(v.GetString()))
                    emails.Add(v.GetString()!);
            }
        }

        var groups = new List<string>();
        if (person.TryGetProperty("memberships", out var memArr) && memArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in memArr.EnumerateArray())
            {
                if (m.TryGetProperty("contactGroupMembership", out var gm)
                    && gm.TryGetProperty("contactGroupId", out var gid)
                    && gid.GetString() is { } groupId)
                {
                    groups.Add(groupId);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(displayName) && emails.Count > 0)
            displayName = emails[0];

        return new ContactRecord(id, displayName, emails, groups);
    }
}
