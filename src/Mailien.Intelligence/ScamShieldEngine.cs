using System.Text.RegularExpressions;
using Mailien.AI;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Intelligence;

public sealed record AuthResultsSummary(
    string? Spf,
    string? Dkim,
    string? Dmarc)
{
    public bool SpfFailed => Spf is "fail" or "softfail";
    public bool DkimFailed => Dkim == "fail";
    public bool DmarcFailed => Dmarc == "fail";
    public bool HasFailures => SpfFailed || DkimFailed || DmarcFailed;
}

public sealed record ExtractedMessageDomains(
    string FromDomain,
    string ReturnPathDomain,
    string ReplyToDomain,
    string DkimDomain,
    IReadOnlyList<string> LinkHosts,
    IReadOnlyList<string> LinkDomains,
    IReadOnlyList<string> TrackerImageHosts,
    IReadOnlyList<string> TrackerImageDomains,
    bool HasHiddenTrackerPixel,
    string EspHint,
    IReadOnlyList<string> SiblingClusterDomains);

public sealed record ScamShieldOptions(
    int AiEscalationThreshold = 25,
    bool EnableDomainIntel = true,
    string AutoLabelName = "Scam Check");

public sealed partial class ScamShieldEngine : IScamShieldEngine
{
    private static readonly HashSet<string> BulkOutreachEsps = new(StringComparer.OrdinalIgnoreCase)
    {
        "mailgun", "sendgrid", "amazonses", "sparkpost", "mailchimp", "postmark"
    };

    private readonly ILocalStore _store;
    private readonly IDomainIntelChecker? _domainIntel;
    private readonly ScamShieldAiAnalyzer? _aiAnalyzer;
    private readonly ScamShieldOptions _options;
    private readonly HashSet<string> _ownAddresses;
    private readonly TimeProvider _time;

    public ScamShieldEngine(
        ILocalStore store,
        IDomainIntelChecker? domainIntel = null,
        ScamShieldAiAnalyzer? aiAnalyzer = null,
        ScamShieldOptions? options = null,
        IEnumerable<string>? ownAddresses = null,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _domainIntel = domainIntel;
        _aiAnalyzer = aiAnalyzer;
        _options = options ?? new ScamShieldOptions();
        _ownAddresses = new HashSet<string>(
            (ownAddresses ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
        _time = timeProvider ?? TimeProvider.System;
    }

    public static AuthResultsSummary ParseAuthenticationResults(string? authResults)
    {
        if (string.IsNullOrWhiteSpace(authResults))
            return new AuthResultsSummary(null, null, null);

        var lower = authResults.ToLowerInvariant();
        string? Extract(Regex re)
        {
            var m = re.Match(lower);
            return m.Success ? m.Groups[1].Value : null;
        }
        return new AuthResultsSummary(
            Spf: Extract(SpfResultRegex()),
            Dkim: Extract(DkimResultRegex()),
            Dmarc: Extract(DmarcResultRegex()));
    }

    public static bool IsLookalikeEmail(string incomingEmail, string knownEmail)
    {
        var inc = incomingEmail.Trim().ToLowerInvariant();
        var known = knownEmail.Trim().ToLowerInvariant();
        if (inc.Length == 0 || known.Length == 0 || inc == known)
            return false;

        var incLocal = NormalizeAlphaNum(EmailLocalPart(inc));
        var knownLocal = NormalizeAlphaNum(EmailLocalPart(known));
        if (incLocal.Length < 4 || knownLocal.Length < 4)
            return false;

        if (incLocal == knownLocal)
            return true;

        return incLocal.Length >= 5
               && knownLocal.Length >= 5
               && Math.Abs(incLocal.Length - knownLocal.Length) <= 2
               && LevenshteinDistance(incLocal, knownLocal) <= 1;
    }

    public static IReadOnlyList<string> DetectDeceptiveLinks(string? html)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(html))
            return warnings;

        foreach (Match m in AnchorRegex().Matches(html))
        {
            var href = m.Groups[1].Value.Trim();
            if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)
                || (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                    && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
                continue;

            var hrefHost = uri.Host.ToLowerInvariant();
            var visible = HtmlTagRegex().Replace(m.Groups[2].Value, string.Empty).Trim();
            if (visible.Contains("http://", StringComparison.OrdinalIgnoreCase)
                || visible.Contains("https://", StringComparison.OrdinalIgnoreCase)
                || visible.Contains("www.", StringComparison.OrdinalIgnoreCase))
            {
                var vm = HostInTextRegex().Match(visible);
                if (vm.Success)
                {
                    var visHost = vm.Groups[1].Value.ToLowerInvariant();
                    if (DomainIntelChecker.RegistrableDomain(visHost) != DomainIntelChecker.RegistrableDomain(hrefHost))
                    {
                        warnings.Add($"Deceptive link: text shows '{visHost}' but links to '{hrefHost}'.");
                        if (warnings.Count >= 3)
                            break;
                    }
                }
            }
        }
        return warnings;
    }

    public static ExtractedMessageDomains ExtractMessageDomains(
        MessageRecord msg,
        string? bodyHtml = null,
        string? returnPath = null,
        string? replyTo = null,
        string? dkimDomain = null)
    {
        var fromDom = DomainIntelChecker.RegistrableDomain(msg.From.Email);
        var returnDom = DomainIntelChecker.RegistrableDomain(returnPath);
        var replyDom = DomainIntelChecker.RegistrableDomain(replyTo);
        var dkimDom = DomainIntelChecker.RegistrableDomain(dkimDomain);

        var linkHosts = new List<string>();
        var linkDomains = new List<string>();
        var trackerHosts = new List<string>();
        var trackerDomains = new List<string>();
        var hasHiddenPixel = false;

        void AddUnique(List<string> list, string value)
        {
            var norm = value.Trim().ToLowerInvariant();
            if (norm.Length > 0 && !list.Contains(norm, StringComparer.OrdinalIgnoreCase))
                list.Add(norm);
        }

        foreach (var h in msg.LinkHosts)
        {
            AddUnique(linkHosts, h);
            AddUnique(linkDomains, DomainIntelChecker.RegistrableDomain(h));
        }

        if (!string.IsNullOrEmpty(msg.BodyText))
        {
            foreach (Match m in HostInTextRegex().Matches(msg.BodyText))
            {
                var h = m.Groups[1].Value;
                if (m.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    AddUnique(linkHosts, h);
                    AddUnique(linkDomains, DomainIntelChecker.RegistrableDomain(h));
                }
            }
        }

        if (!string.IsNullOrEmpty(bodyHtml))
        {
            foreach (Match m in ImgTagRegex().Matches(bodyHtml))
            {
                var attrs = m.Groups[1].Value;
                var srcM = ImgSrcRegex().Match(attrs);
                if (!srcM.Success)
                    continue;
                if (!Uri.TryCreate(srcM.Groups[1].Value.Trim(), UriKind.Absolute, out var srcUri)
                    || (!srcUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                        && !srcUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var host = srcUri.Host.ToLowerInvariant();
                AddUnique(trackerHosts, host);
                AddUnique(trackerDomains, DomainIntelChecker.RegistrableDomain(host));

                var path = srcUri.AbsolutePath.ToLowerInvariant();
                var pixelCue = path.Contains("/o/", StringComparison.Ordinal)
                               || path.Contains("/open/", StringComparison.Ordinal)
                               || path.Contains("/track/", StringComparison.Ordinal)
                               || path.Contains("/pixel", StringComparison.Ordinal)
                               || path.Contains("1x1", StringComparison.Ordinal);
                if (pixelCue || TinyImgAttrRegex().IsMatch(attrs) || TinyImgCssRegex().IsMatch(attrs))
                    hasHiddenPixel = true;
            }
        }

        var espHint = DomainIntelChecker.InferEspHint([], null, $"{returnPath} {msg.AuthResults} {string.Join(' ', trackerHosts)}");

        // Build connected-component sibling/burner domain cluster
        var candidates = new List<string>();
        void AddCandidate(string d)
        {
            if (d.Length == 0) return;
            if (DomainIntelChecker.IsFreeWebmailDomain(d) || DomainIntelChecker.IsKnownEstablishedPlatformDomain(d)) return;
            AddUnique(candidates, d);
        }

        AddCandidate(fromDom);
        AddCandidate(returnDom);
        AddCandidate(replyDom);
        AddCandidate(dkimDom);
        foreach (var d in trackerDomains) AddCandidate(d);
        foreach (var d in linkDomains) AddCandidate(d);

        var cluster = FindLargestOrFromCluster(candidates, fromDom);

        return new ExtractedMessageDomains(
            fromDom, returnDom, replyDom, dkimDom,
            linkHosts, linkDomains, trackerHosts, trackerDomains,
            hasHiddenPixel, espHint, cluster);
    }

    public async Task<ScamAssessmentRecord> AssessMessageAsync(
        MessageRecord message,
        ScamContext? context = null,
        bool allowRemoteAi = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = _time.GetUtcNow();
        var fromEmail = message.From.Email.Trim().ToLowerInvariant();
        var fromName = message.From.Name.Trim();

        if (string.IsNullOrEmpty(fromEmail) || await IsOwnAddressAsync(fromEmail, ct).ConfigureAwait(false))
            return new ScamAssessmentRecord(message.Id, message.ThreadId, message.AccountId, 0, [], null, null, now);

        if (await IsSenderTrustedAsync(fromEmail, ct).ConfigureAwait(false))
            return new ScamAssessmentRecord(message.Id, message.ThreadId, message.AccountId, 0, [], null, "safe", now);

        var existing = await _store.GetScamAssessmentAsync(message.Id, ct).ConfigureAwait(false);
        if (string.Equals(existing?.UserVerdict, "safe", StringComparison.OrdinalIgnoreCase))
            return existing!;

        // 0. Persistent blocklist check (From, Reply-To, Return-Path)
        var replyTo = context?.ReplyTo ?? string.Empty;
        var returnPath = context?.ReturnPath ?? string.Empty;
        if (await IsBlockedAsync(fromEmail, ct).ConfigureAwait(false)
            || (!string.IsNullOrWhiteSpace(replyTo) && await IsBlockedAsync(replyTo, ct).ConfigureAwait(false))
            || (!string.IsNullOrWhiteSpace(returnPath) && await IsBlockedAsync(returnPath, ct).ConfigureAwait(false)))
        {
            var blocked = new ScamAssessmentRecord(
                message.Id, message.ThreadId, message.AccountId,
                LocalScore: 100,
                LocalFlags: [$"Blocked sender/domain rule matched for '{fromEmail}'."],
                AiVerdict: null,
                UserVerdict: "scam",
                CheckedAt: now);
            await _store.UpsertScamAssessmentAsync(blocked, ct).ConfigureAwait(false);
            return blocked;
        }

        var score = 0;
        var flags = new List<string>();
        var fromDom = EmailDomain(fromEmail);
        var established = context?.IsEstablishedCorrespondent ?? false;

        // 1. Display-name contact & lookalike impersonation check
        var knownForName = new List<string>();
        if (context?.KnownContactEmailsForDisplayName is { Count: > 0 })
            knownForName.AddRange(context.KnownContactEmailsForDisplayName);

        var contacts = await _store.GetContactsAsync(limit: 500, ct: ct).ConfigureAwait(false);
        if (fromName.Length >= 3)
        {
            foreach (var c in contacts)
            {
                if (string.Equals(c.DisplayName.Trim(), fromName, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var em in c.Emails)
                    {
                        var norm = em.Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(norm) && !knownForName.Contains(norm, StringComparer.OrdinalIgnoreCase))
                            knownForName.Add(norm);
                    }
                }
            }
        }

        var impersonationDetected = false;
        if (knownForName.Count > 0 && !knownForName.Contains(fromEmail, StringComparer.OrdinalIgnoreCase))
        {
            impersonationDetected = true;
            var lookalikeMatch = knownForName.FirstOrDefault(ke => IsLookalikeEmail(fromEmail, ke));
            if (lookalikeMatch is not null)
            {
                score += 70;
                flags.Add($"Possible impersonation: '{fromName}' normally uses {lookalikeMatch}, not lookalike {fromEmail}.");
            }
            else
            {
                score += 55;
                flags.Add($"Display name matches known contact '{fromName}' ({knownForName[0]}), but arrived from {fromEmail}.");
            }
        }

        if (!impersonationDetected && !established)
        {
            foreach (var c in contacts)
            {
                var match = c.Emails.FirstOrDefault(ke => IsLookalikeEmail(fromEmail, ke));
                if (match is not null)
                {
                    impersonationDetected = true;
                    score += 50;
                    flags.Add($"Sender '{fromEmail}' closely resembles known contact {c.DisplayName} ({match}).");
                    break;
                }
            }
        }

        // 2. Authentication-Results (SPF / DKIM / DMARC), Reply-To mismatch, Punycode
        var auth = ParseAuthenticationResults(string.IsNullOrEmpty(message.AuthResults) ? context?.AuthResults : message.AuthResults);
        if (auth.DmarcFailed)
        {
            score += 30;
            flags.Add("Failed DMARC sender authentication.");
        }
        if (auth.SpfFailed)
        {
            score += 20;
            flags.Add("Failed SPF domain verification.");
        }
        if (auth.DkimFailed)
        {
            score += 20;
            flags.Add("Failed DKIM cryptographic signature check.");
        }

        var normReplyTo = replyTo.Trim().ToLowerInvariant();
        if (normReplyTo.Length > 0 && normReplyTo != fromEmail)
        {
            var replyDom = EmailDomain(normReplyTo);
            if (DomainIntelChecker.RegistrableDomain(replyDom) != DomainIntelChecker.RegistrableDomain(fromDom))
            {
                if (DomainIntelChecker.IsFreeWebmailDomain(replyDom) && !DomainIntelChecker.IsFreeWebmailDomain(fromDom))
                {
                    score += 35;
                    flags.Add($"Reply-To redirects to free webmail ({normReplyTo}) instead of sender domain ({fromDom}).");
                }
                else if (!established)
                {
                    score += 20;
                    flags.Add($"Reply-To address ({normReplyTo}) differs from sender ({fromEmail}).");
                }
            }
        }

        if (fromDom.Contains("xn--", StringComparison.OrdinalIgnoreCase))
        {
            score += 35;
            flags.Add($"Sender domain uses Punycode lookalike encoding ({fromDom}).");
        }

        // 3. Content & social-engineering signals
        var bodyForScan = QuoteStripRegex().Split(message.BodyText ?? string.Empty)[0];
        var combined = $"{message.Subject}\n{bodyForScan}".ToLowerInvariant();

        if (GiftCardRegex().IsMatch(combined))
        {
            score += established ? 20 : 40;
            flags.Add("Requests or discusses gift cards / vouchers.");
        }
        if (!established && WireCryptoRegex().IsMatch(combined))
        {
            score += 25;
            flags.Add("Contains urgent wire transfer, crypto, or payment request language.");
        }
        if (UrgencySecrecyRegex().IsMatch(combined))
        {
            var pts = (established && !impersonationDetected) ? 8 : 20;
            score += pts;
            if (pts >= 15)
                flags.Add("Uses social-engineering urgency or secrecy phrasing.");
        }

        // 4. Deceptive link check + suspicious domains / sibling cluster / domain intel
        var deceptive = DetectDeceptiveLinks(message.BodyText);
        if (deceptive.Count > 0)
        {
            score += 45;
            flags.AddRange(deceptive);
        }

        DomainIntelRecord? fromIntel = null;
        if (!established)
        {
            var doms = ExtractMessageDomains(message, returnPath: returnPath, replyTo: normReplyTo);
            if (doms.HasHiddenTrackerPixel)
            {
                score += 10;
                flags.Add("Contains hidden tracking pixel URL.");
            }
            if (doms.SiblingClusterDomains.Count >= 2)
            {
                score += 25;
                flags.Add($"Uses multi-domain lookalike cluster: {string.Join(", ", doms.SiblingClusterDomains)}.");
            }

            if (_options.EnableDomainIntel && _domainIntel is not null && !string.IsNullOrEmpty(doms.FromDomain))
            {
                fromIntel = await _domainIntel.CheckDomainAsync(doms.FromDomain, ct).ConfigureAwait(false);
                if (fromIntel.AgeDays is >= 0 and < 30)
                {
                    score += 25;
                    flags.Add($"Sender domain '{doms.FromDomain}' registered very recently ({fromIntel.AgeDays} days ago).");
                }
                else if (fromIntel.AgeDays is >= 30 and < 90)
                {
                    score += 15;
                    flags.Add($"Sender domain '{doms.FromDomain}' is newly registered ({fromIntel.AgeDays} days ago).");
                }

                var otherLinks = doms.LinkDomains
                    .Where(ld => ld != doms.FromDomain && !DomainIntelChecker.IsFreeWebmailDomain(ld) && !DomainIntelChecker.IsKnownEstablishedPlatformDomain(ld))
                    .ToList();
                if (!fromIntel.HasWebRecord && fromIntel.AgeDays >= 0 && otherLinks.Count > 0)
                {
                    score += 25;
                    flags.Add($"Sender domain '{doms.FromDomain}' has no web DNS record while linking to: {string.Join(", ", otherLinks)}.");
                }

                var esp = !string.IsNullOrEmpty(doms.EspHint) ? doms.EspHint : fromIntel.EspHint;
                if (fromIntel.AgeDays is >= 0 and < 90 && BulkOutreachEsps.Contains(esp))
                {
                    score += 10;
                    flags.Add($"Newly registered domain sending via bulk outreach ESP ({esp}).");
                }
            }
        }

        score = Math.Clamp(score, 0, 100);

        // 5. Optional AI escalation when score >= threshold
        AiVerdict? aiVerdict = null;
        if (allowRemoteAi && _aiAnalyzer is not null && score >= _options.AiEscalationThreshold)
        {
            var aiCtx = new ScamContext
            {
                FromName = fromName,
                FromEmail = fromEmail,
                ReplyTo = normReplyTo,
                ReturnPath = returnPath,
                AuthResults = message.AuthResults,
                Subject = message.Subject,
                IsEstablishedCorrespondent = established,
                KnownContactEmailsForDisplayName = knownForName.Count > 0 ? knownForName : null,
                LocalHeuristicScore = score,
                LocalHeuristicFlags = flags,
                LinkHosts = message.LinkHosts,
                BodyText = message.BodyText ?? string.Empty
            };
            try
            {
                var result = await _aiAnalyzer.AnalyzeAsync(aiCtx, ct).ConfigureAwait(false);
                aiVerdict = result.Verdict;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                flags.Add($"AI escalation unavailable: {ex.Message}");
            }
        }

        var record = new ScamAssessmentRecord(
            MessageId: message.Id,
            ThreadId: message.ThreadId,
            AccountId: message.AccountId,
            LocalScore: score,
            LocalFlags: flags,
            AiVerdict: aiVerdict,
            UserVerdict: existing?.UserVerdict,
            CheckedAt: now,
            DomainIntel: fromIntel,
            UserVerdictAt: existing?.UserVerdictAt);

        await _store.UpsertScamAssessmentAsync(record, ct).ConfigureAwait(false);
        return record;
    }

    public async Task SetUserVerdictAsync(string messageId, string verdict, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var norm = verdict.Trim().ToLowerInvariant();
        var now = _time.GetUtcNow();
        var existing = await _store.GetScamAssessmentAsync(messageId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            await _store.UpsertScamAssessmentAsync(existing with { UserVerdict = norm, UserVerdictAt = now }, ct).ConfigureAwait(false);
            return;
        }
        var msg = await _store.GetMessageAsync(messageId, ct).ConfigureAwait(false);
        await _store.UpsertScamAssessmentAsync(new ScamAssessmentRecord(
            MessageId: messageId,
            ThreadId: msg?.ThreadId ?? string.Empty,
            AccountId: msg?.AccountId ?? string.Empty,
            LocalScore: msg?.LocalScamScore ?? 0,
            LocalFlags: [],
            AiVerdict: null,
            UserVerdict: norm,
            CheckedAt: now,
            UserVerdictAt: now), ct).ConfigureAwait(false);
    }

    public async Task<bool> IsSenderTrustedAsync(string senderEmail, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(senderEmail))
            return false;
        var norm = senderEmail.Trim().ToLowerInvariant();
        var trusted = await _store.GetTrustedSendersAsync(ct).ConfigureAwait(false);
        return trusted.Any(t => string.Equals(t.SenderEmail, norm, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> IsBlockedAsync(string senderEmail, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(senderEmail))
            return false;
        var norm = senderEmail.Trim().ToLowerInvariant();
        var domain = EmailDomain(norm);
        var entries = await _store.GetBlockedEntriesAsync(ct).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            var val = entry.Value.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(val))
                continue;
            if (string.Equals(entry.Kind, "sender", StringComparison.OrdinalIgnoreCase) && norm == val)
                return true;
            if (string.Equals(entry.Kind, "domain", StringComparison.OrdinalIgnoreCase)
                && (domain == val || domain.EndsWith("." + val, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private async Task<bool> IsOwnAddressAsync(string email, CancellationToken ct)
    {
        if (_ownAddresses.Contains(email))
            return true;
        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        return accounts.Any(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> FindLargestOrFromCluster(List<string> candidates, string fromDomain)
    {
        if (candidates.Count < 2)
            return [];

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var components = new List<List<string>>();
        foreach (var seed in candidates)
        {
            if (!visited.Add(seed))
                continue;
            var comp = new List<string>();
            var q = new Queue<string>();
            q.Enqueue(seed);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                comp.Add(cur);
                foreach (var other in candidates)
                {
                    if (!visited.Contains(other) && DomainsRelated(cur, other))
                    {
                        visited.Add(other);
                        q.Enqueue(other);
                    }
                }
            }
            if (comp.Count >= 2)
                components.Add(candidates.Where(c => comp.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList());
        }

        if (components.Count == 0)
            return [];
        var withFrom = components.FirstOrDefault(c => !string.IsNullOrEmpty(fromDomain) && c.Contains(fromDomain, StringComparer.OrdinalIgnoreCase));
        return withFrom ?? components.OrderByDescending(c => c.Count).First();
    }

    private static bool DomainsRelated(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0 || string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return false;
        var stemA = DomainIntelChecker.BrandStem(a);
        var stemB = DomainIntelChecker.BrandStem(b);
        if (stemA.Length > 0 && string.Equals(stemA, stemB, StringComparison.OrdinalIgnoreCase))
            return true;
        if (stemA.Length >= 6 && stemB.Length >= 6 && (stemA.Contains(stemB, StringComparison.OrdinalIgnoreCase) || stemB.Contains(stemA, StringComparison.OrdinalIgnoreCase)))
            return true;

        var sldA = a.Split('.')[0].Replace("-", string.Empty, StringComparison.Ordinal);
        var sldB = b.Split('.')[0].Replace("-", string.Empty, StringComparison.Ordinal);
        return sldA.Length >= 6 && sldB.Length >= 6 && (sldA.Contains(sldB, StringComparison.OrdinalIgnoreCase) || sldB.Contains(sldA, StringComparison.OrdinalIgnoreCase));
    }

    private static string EmailDomain(string email)
    {
        var at = email.LastIndexOf('@');
        return at >= 0 && at < email.Length - 1 ? email[(at + 1)..].Trim().ToLowerInvariant() : string.Empty;
    }

    private static string EmailLocalPart(string email)
    {
        var at = email.LastIndexOf('@');
        return at >= 0 ? email[..at].Trim().ToLowerInvariant() : email.Trim().ToLowerInvariant();
    }

    private static string NormalizeAlphaNum(string s) =>
        new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static int LevenshteinDistance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    [GeneratedRegex(@"\bspf=(pass|fail|softfail|neutral|none|temperror|permerror)\b", RegexOptions.CultureInvariant)]
    private static partial Regex SpfResultRegex();

    [GeneratedRegex(@"\bdkim=(pass|fail|neutral|none|temperror|permerror)\b", RegexOptions.CultureInvariant)]
    private static partial Regex DkimResultRegex();

    [GeneratedRegex(@"\bdmarc=(pass|fail|bestguesspass|none|temperror|permerror)\b", RegexOptions.CultureInvariant)]
    private static partial Regex DmarcResultRegex();

    [GeneratedRegex(@"\b(apple gift cards?|gift vouchers?|gift cards?|steam cards?|google play cards?|itunes cards?|razor gold|target gift cards?|scratch off|gift card codes?|denomination)\b", RegexOptions.CultureInvariant)]
    private static partial Regex GiftCardRegex();

    [GeneratedRegex(@"\b(wire transfer|western union|moneygram|send bitcoin|crypto wallet|usdt|urgent payment|overdue invoice|bank routing number)\b", RegexOptions.CultureInvariant)]
    private static partial Regex WireCryptoRegex();

    [GeneratedRegex(@"\b(please kindly|kindly let me know|kindly keep me|quick favor|discreet favor|do not call|don't call|in a meeting right now|keep this confidential|account will be suspended|verify your account immediately|unusual login activity)\b", RegexOptions.CultureInvariant)]
    private static partial Regex UrgencySecrecyRegex();

    [GeneratedRegex(@"\nOn .+ wrote:\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuoteStripRegex();

    [GeneratedRegex(@"<a\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"(?:https?://)?([a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9-]{2,})+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HostInTextRegex();

    [GeneratedRegex(@"<img\b([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ImgTagRegex();

    [GeneratedRegex(@"\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImgSrcRegex();

    [GeneratedRegex(@"\b(?:width|height)\s*=\s*[""']?\s*[01](?:px)?\s*[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TinyImgAttrRegex();

    [GeneratedRegex(@"(?:width|height)\s*:\s*[01]px|display\s*:\s*none", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TinyImgCssRegex();
}
