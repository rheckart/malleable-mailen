using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed class GoogleContactsProvider(HttpClient httpClient, ISecretStore secrets, string baseUrl = GoogleContactsProvider.DefaultBaseUrl) : IContactsProvider
{
    public const string DefaultBaseUrl = "https://people.googleapis.com/v1";

    readonly HttpClient http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    readonly ISecretStore secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    readonly string baseUrl = baseUrl.TrimEnd('/');

    public string ProviderKind => "google_contacts";

    public async Task<ContactsSyncResult> SyncContactsAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        var defaultBook = new AddressBookRecord($"google:{account.Id}:contacts", account.Id, "Google Contacts", IsDefault: true, IsReadOnly: false);
        string? activeCursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        bool didFullSync = activeCursor is null;

    loop_attempt: for (int attempt = 0; attempt < 2; attempt++)
        {
            var contacts = new List<ContactRecord>();
            var deletedIds = new List<string>();
            string? pageToken = null;
            string? nextCursor = activeCursor;

            do
            {
                string url = $"{this.baseUrl}/people/me/connections?personFields=names,emailAddresses,memberships&pageSize=200&requestSyncToken=true";
                if (!string.IsNullOrWhiteSpace(activeCursor))
                    url += $"&syncToken={Uri.EscapeDataString(activeCursor)}";
                if (!string.IsNullOrWhiteSpace(pageToken))
                    url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

                using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
                    http, this.secrets, account, () => new HttpRequestMessage(HttpMethod.Get, url), "Google Contacts", ct).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Gone && !string.IsNullOrWhiteSpace(activeCursor) && attempt == 0)
                {
                    activeCursor = null;
                    didFullSync = true;
                    continue loop_attempt;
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
                        string id = person.TryGetProperty("resourceName", out var rn) ? rn.GetString() ?? string.Empty : string.Empty;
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

            return new ContactsSyncResult(account.Id, nextCursor, [defaultBook], contacts, deletedIds, FullSync: didFullSync);
        }

        return new ContactsSyncResult(account.Id, null, [defaultBook], [], [], FullSync: true);
    }

    public async Task<ContactRecord> UpsertContactAsync(AccountRecord account, string addressBookId, ContactRecord contact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        string[] nameParts = contact.DisplayName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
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

        string payloadJson = payload.ToJsonString();
        string url = contact.Id.StartsWith("people/", StringComparison.Ordinal)
            ? $"{this.baseUrl}/{contact.Id}:updateContact?updatePersonFields=names,emailAddresses"
            : $"{this.baseUrl}/people:createContact";
        var method = contact.Id.StartsWith("people/", StringComparison.Ordinal) ? new HttpMethod("PATCH") : HttpMethod.Post;

        using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
            http,
            this.secrets,
            account,
            () => new HttpRequestMessage(method, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            },
            "Google Contacts",
            ct).ConfigureAwait(false);
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, json, "Google Contacts");

        using var doc = JsonDocument.Parse(json);
        return ParsePerson(doc.RootElement);
    }

    public async Task DeleteContactAsync(AccountRecord account, string addressBookId, string contactId, CancellationToken ct = default)
    {
        string url = $"{this.baseUrl}/{contactId}:deleteContact";
        using var resp = await GoogleOAuthHttpHelper.SendWithAuthRetryAsync(
            http, this.secrets, account, () => new HttpRequestMessage(HttpMethod.Delete, url), "Google Contacts", ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound && !resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Google Contacts");
    }

    static ContactRecord ParsePerson(JsonElement person)
    {
        string id = person.TryGetProperty("resourceName", out var rn) ? rn.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        string displayName = string.Empty;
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
