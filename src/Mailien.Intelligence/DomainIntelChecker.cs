using System.Net;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Intelligence;

public sealed record DnsProbeResult(
    bool HasMxRecord,
    bool HasWebRecord,
    IReadOnlyList<string> MxHosts,
    string SpfRecord);

public interface IDnsLookupClient
{
    Task<DnsProbeResult> ProbeAsync(string domain, CancellationToken ct = default);
}

public sealed class SystemDnsLookupClient : IDnsLookupClient
{
    private readonly HttpClient? _dohHttp;
    private readonly string _dohEndpoint;

    public SystemDnsLookupClient(HttpClient? dohHttpClient = null, string dohEndpoint = "https://dns.google/resolve")
    {
        _dohHttp = dohHttpClient;
        _dohEndpoint = dohEndpoint;
    }

    public async Task<DnsProbeResult> ProbeAsync(string domain, CancellationToken ct = default)
    {
        var hasWeb = false;
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(domain, ct).ConfigureAwait(false);
            hasWeb = addrs.Length > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            hasWeb = false;
        }

        if (_dohHttp is null)
            return new DnsProbeResult(HasMxRecord: false, HasWebRecord: hasWeb, MxHosts: [], SpfRecord: string.Empty);

        var mxHosts = await QueryDohRecordsAsync(domain, "MX", ct).ConfigureAwait(false);
        var txtRecords = await QueryDohRecordsAsync(domain, "TXT", ct).ConfigureAwait(false);
        var spf = txtRecords.FirstOrDefault(t => t.Contains("v=spf1", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;

        return new DnsProbeResult(
            HasMxRecord: mxHosts.Count > 0,
            HasWebRecord: hasWeb,
            MxHosts: mxHosts,
            SpfRecord: spf);
    }

    private async Task<List<string>> QueryDohRecordsAsync(string domain, string type, CancellationToken ct)
    {
        var results = new List<string>();
        try
        {
            using var resp = await _dohHttp!.GetAsync($"{_dohEndpoint}?name={Uri.EscapeDataString(domain)}&type={type}", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return results;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Answer", out var ans) && ans.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in ans.EnumerateArray())
                {
                    if (entry.TryGetProperty("data", out var data) && data.GetString() is { } val)
                        results.Add(val.Trim().Trim('"'));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Passive lookup: silently tolerate offline/DoH failures.
        }
        return results;
    }
}

public sealed class DomainIntelChecker : IDomainIntelChecker
{
    public const string DefaultBootstrapUrl = "https://data.iana.org/rdap/dns.json";

    private static readonly HashSet<string> MultiPartSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk",
        "com.au", "net.au", "org.au", "edu.au", "gov.au",
        "co.nz", "co.jp", "ne.jp", "or.jp",
        "com.br", "com.mx", "co.in", "co.za",
        "com.sg", "com.hk", "co.kr", "com.tr", "com.tw", "com.ar"
    };

    private static readonly HashSet<string> FreeWebmailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "yahoo.com", "ymail.com",
        "hotmail.com", "outlook.com", "live.com", "msn.com",
        "aol.com", "icloud.com", "me.com", "proton.me",
        "protonmail.com", "fastmail.com", "fastmail.fm",
        "gmx.com", "mail.com", "zoho.com", "hey.com",
        "pm.me", "tuta.com", "tutanota.com"
    };

    private static readonly HashSet<string> KnownPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "google.com", "googleapis.com", "gstatic.com",
        "apple.com", "microsoft.com", "office.com",
        "github.com", "gitlab.com", "linkedin.com",
        "calendly.com", "zoom.us", "stripe.com",
        "amazon.com", "amazonaws.com", "cloudfront.net",
        "cloudflare.com", "vercel.app", "netlify.app",
        "mailgun.org", "sendgrid.net", "amazonses.com",
        "sparkpostmail.com", "postmarkapp.com", "mailchimp.com",
        "mandrillapp.com", "hubspot.com", "intercom.io",
        "zendesk.com", "salesforce.com", "slack.com",
        "notion.so", "figma.com", "atlassian.com",
        "dropbox.com", "docusign.com", "w3.org", "schema.org"
    };

    private static readonly HashSet<string> ReservedDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "example.com", "example.org", "example.net", "localhost"
    };

    private static readonly HashSet<string> ReservedTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "example", "test", "invalid", "localhost", "local", "internal", "arpa"
    };

    private readonly ILocalStore _store;
    private readonly HttpClient _http;
    private readonly IDnsLookupClient _dns;
    private readonly string _bootstrapUrl;
    private readonly bool _allowReservedDomains;
    private readonly TimeProvider _time;
    private Dictionary<string, string>? _tldRdapMap;

    public DomainIntelChecker(
        ILocalStore store,
        HttpClient httpClient,
        IDnsLookupClient? dnsClient = null,
        string bootstrapUrl = DefaultBootstrapUrl,
        bool allowReservedDomains = false,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _dns = dnsClient ?? new SystemDnsLookupClient(httpClient);
        _bootstrapUrl = bootstrapUrl;
        _allowReservedDomains = allowReservedDomains;
        _time = timeProvider ?? TimeProvider.System;
    }

    public static string RegistrableDomain(string? hostOrEmail)
    {
        if (string.IsNullOrWhiteSpace(hostOrEmail))
            return string.Empty;

        var host = hostOrEmail.Trim().ToLowerInvariant();
        var at = host.LastIndexOf('@');
        if (at >= 0)
            host = host[(at + 1)..].Trim();
        host = host.TrimEnd('.');
        if (host.Length == 0)
            return string.Empty;
        if (IPAddress.TryParse(host, out _))
            return host;

        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return host;

        var lastTwo = $"{parts[^2]}.{parts[^1]}";
        if (parts.Length >= 3 && MultiPartSuffixes.Contains(lastTwo))
            return $"{parts[^3]}.{lastTwo}";
        return lastTwo;
    }

    public static string BrandStem(string domain)
    {
        var norm = RegistrableDomain(domain);
        if (norm.Length == 0)
            return string.Empty;

        var dot = norm.IndexOf('.');
        var sld = (dot >= 0 ? norm[..dot] : norm).ToLowerInvariant().Replace("-", string.Empty, StringComparison.Ordinal);
        string[] prefixes = ["get", "try", "use", "go", "my", "the", "join", "hey", "hi"];
        string[] suffixes = ["hq", "mail", "mailer", "email", "app", "team", "labs", "studio", "inc", "io", "dev", "tech", "online", "official", "hello", "contact", "work", "jobs", "careers"];

        foreach (var pfx in prefixes)
        {
            if (sld.StartsWith(pfx, StringComparison.Ordinal) && sld.Length - pfx.Length >= 5)
            {
                sld = sld[pfx.Length..];
                break;
            }
        }
        foreach (var sfx in suffixes)
        {
            if (sld.EndsWith(sfx, StringComparison.Ordinal) && sld.Length - sfx.Length >= 5)
            {
                sld = sld[..^sfx.Length];
                break;
            }
        }
        return sld;
    }

    public static bool IsFreeWebmailDomain(string domain) =>
        FreeWebmailDomains.Contains(RegistrableDomain(domain));

    public static bool IsKnownEstablishedPlatformDomain(string domain) =>
        KnownPlatforms.Contains(RegistrableDomain(domain));

    public static bool IsReservedOrNonPublicDomain(string domain)
    {
        var norm = RegistrableDomain(domain);
        if (norm.Length == 0 || !norm.Contains('.'))
            return true;
        if (IPAddress.TryParse(norm, out _))
            return true;
        if (ReservedDomains.Contains(norm))
            return true;
        var dot = norm.LastIndexOf('.');
        var tld = dot >= 0 ? norm[(dot + 1)..] : norm;
        return ReservedTlds.Contains(tld);
    }

    public static string InferEspHint(IEnumerable<string> mxHosts, string? spfRecord, string? extraHints = null)
    {
        var hay = $"{string.Join(' ', mxHosts)} {spfRecord} {extraHints}".ToLowerInvariant();
        if (hay.Contains("mailgun", StringComparison.Ordinal)) return "mailgun";
        if (hay.Contains("sendgrid", StringComparison.Ordinal)) return "sendgrid";
        if (hay.Contains("amazonses.com", StringComparison.Ordinal)) return "amazonses";
        if (hay.Contains("sparkpost", StringComparison.Ordinal)) return "sparkpost";
        if (hay.Contains("mandrillapp.com", StringComparison.Ordinal) || hay.Contains("mcsv.net", StringComparison.Ordinal) || hay.Contains("mailchimp", StringComparison.Ordinal)) return "mailchimp";
        if (hay.Contains("postmarkapp.com", StringComparison.Ordinal)) return "postmark";
        if (hay.Contains("zoho", StringComparison.Ordinal)) return "zoho";
        if (hay.Contains("_spf.google", StringComparison.Ordinal) || hay.Contains("google.com", StringComparison.Ordinal) || hay.Contains("googlemail.com", StringComparison.Ordinal)) return "google";
        if (hay.Contains("spf.protection.outlook", StringComparison.Ordinal) || hay.Contains("outlook.com", StringComparison.Ordinal)) return "microsoft";
        if (hay.Contains("messagingengine.com", StringComparison.Ordinal) || hay.Contains("fastmail", StringComparison.Ordinal)) return "fastmail";
        return string.Empty;
    }

    public async Task<DomainIntelRecord> CheckDomainAsync(string domain, CancellationToken ct = default)
    {
        var reg = RegistrableDomain(domain);
        if (string.IsNullOrEmpty(reg))
            return new DomainIntelRecord(string.Empty, -1, string.Empty, false, false, string.Empty);

        // 1. Check persistent cache in ILocalStore first.
        var cached = await _store.GetDomainIntelAsync(reg, ct).ConfigureAwait(false);
        if (cached is not null)
            return cached;

        // 2. Skip network calls for known free webmail, established platforms, or reserved domains.
        if (IsFreeWebmailDomain(reg) || IsKnownEstablishedPlatformDomain(reg))
        {
            var known = new DomainIntelRecord(reg, -1, string.Empty, true, true, string.Empty);
            return known;
        }
        if (!_allowReservedDomains && IsReservedOrNonPublicDomain(reg))
            return new DomainIntelRecord(reg, -1, string.Empty, false, false, string.Empty);

        // 3. Query RDAP + DNS passively in parallel.
        var rdapTask = LookupRdapAsync(reg, ct);
        var dnsTask = _dns.ProbeAsync(reg, ct);
        await Task.WhenAll(rdapTask, dnsTask).ConfigureAwait(false);

        var (ageDays, registrar) = rdapTask.Result;
        var dns = dnsTask.Result;
        var espHint = InferEspHint(dns.MxHosts, dns.SpfRecord);

        var record = new DomainIntelRecord(
            Domain: reg,
            AgeDays: ageDays,
            Registrar: registrar,
            HasMxRecord: dns.HasMxRecord,
            HasWebRecord: dns.HasWebRecord,
            EspHint: espHint);

        await _store.UpsertDomainIntelAsync(record, ct).ConfigureAwait(false);
        return record;
    }

    private async Task<(int AgeDays, string Registrar)> LookupRdapAsync(string domain, CancellationToken ct)
    {
        try
        {
            var baseUrl = await ResolveRdapBaseUrlAsync(domain, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(baseUrl))
                return (-1, string.Empty);

            var url = $"{baseUrl.TrimEnd('/')}/domain/{Uri.EscapeDataString(domain)}";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (-1, string.Empty);

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var ageDays = -1;
            if (root.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
            {
                foreach (var ev in events.EnumerateArray())
                {
                    var action = ev.TryGetProperty("eventAction", out var a) ? a.GetString() : null;
                    if (string.Equals(action, "registration", StringComparison.OrdinalIgnoreCase)
                        && ev.TryGetProperty("eventDate", out var ed)
                        && DateTimeOffset.TryParse(ed.GetString(), out var regDate))
                    {
                        ageDays = Math.Max(0, (int)(_time.GetUtcNow() - regDate).TotalDays);
                        break;
                    }
                }
            }

            var registrar = ExtractRegistrar(root);
            return (ageDays, registrar);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, string.Empty);
        }
    }

    private async Task<string?> ResolveRdapBaseUrlAsync(string domain, CancellationToken ct)
    {
        if (_tldRdapMap is null)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var resp = await _http.GetAsync(_bootstrapUrl, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("services", out var services) && services.ValueKind == JsonValueKind.Array)
                {
                    foreach (var svc in services.EnumerateArray())
                    {
                        if (svc.ValueKind != JsonValueKind.Array || svc.GetArrayLength() < 2)
                            continue;
                        var tlds = svc[0];
                        var urls = svc[1];
                        if (tlds.ValueKind != JsonValueKind.Array || urls.ValueKind != JsonValueKind.Array || urls.GetArrayLength() == 0)
                            continue;
                        var chosen = urls[0].GetString();
                        if (string.IsNullOrWhiteSpace(chosen))
                            continue;
                        foreach (var t in tlds.EnumerateArray())
                        {
                            var tld = t.GetString()?.Trim().TrimStart('.').ToLowerInvariant();
                            if (!string.IsNullOrEmpty(tld))
                                map[tld] = chosen;
                        }
                    }
                }
            }
            _tldRdapMap = map;
        }

        var dot = domain.LastIndexOf('.');
        var domainTld = dot >= 0 ? domain[(dot + 1)..] : domain;
        return _tldRdapMap.GetValueOrDefault(domainTld);
    }

    private static string ExtractRegistrar(JsonElement root)
    {
        if (!root.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Array)
            return string.Empty;

        foreach (var ent in entities.EnumerateArray())
        {
            var isRegistrar = false;
            if (ent.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in roles.EnumerateArray())
                {
                    if (string.Equals(r.GetString(), "registrar", StringComparison.OrdinalIgnoreCase))
                    {
                        isRegistrar = true;
                        break;
                    }
                }
            }
            if (!isRegistrar)
                continue;

            if (ent.TryGetProperty("vcardArray", out var vcard) && vcard.ValueKind == JsonValueKind.Array && vcard.GetArrayLength() >= 2 && vcard[1].ValueKind == JsonValueKind.Array)
            {
                string orgFallback = string.Empty;
                foreach (var prop in vcard[1].EnumerateArray())
                {
                    if (prop.ValueKind != JsonValueKind.Array || prop.GetArrayLength() < 4)
                        continue;
                    var key = prop[0].GetString()?.Trim().ToLowerInvariant();
                    var val = prop[3].ValueKind == JsonValueKind.String ? prop[3].GetString()?.Trim() ?? string.Empty : string.Empty;
                    if (key == "fn" && !string.IsNullOrEmpty(val))
                        return val;
                    if (key == "org" && string.IsNullOrEmpty(orgFallback) && !string.IsNullOrEmpty(val))
                        orgFallback = val;
                }
                if (!string.IsNullOrEmpty(orgFallback))
                    return orgFallback;
            }

            if (ent.TryGetProperty("handle", out var handle) && handle.ValueKind == JsonValueKind.String)
                return handle.GetString()?.Trim() ?? string.Empty;
        }
        return string.Empty;
    }
}
