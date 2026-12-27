using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Specs;

namespace Mailien.Intelligence;

public interface IBuiltInLens
{
    string Id { get; }
    string Name { get; }
    LensSpec Spec { get; }
    string SpecYaml { get; }
    LensEvaluationResult Evaluate(MessageRecord message);
}

public static partial class OtpLensDetector
{
    const int MaxScanChars = 32768;
    const int NearBefore = 32;
    const int NearAfter = 140;

    static readonly HashSet<string> RejectedPrefixWords =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "zip", "postal", "area", "promo", "promotional", "coupon", "discount", "voucher",
        "offer", "referral", "gift", "error", "status", "exit", "return", "http",
        "color", "colour", "hex", "source", "vs", "claude", "qr", "bar", "dress",
        "country", "routing", "swift", "iban", "sort", "tracking", "order", "booking",
        "reservation", "flight", "product", "item", "sku", "hs", "tax", "building",
        "penal", "civil", "airport", "currency", "language", "branch", "merchant"
    ];

    public static string ExtractCode(string subject, string bodyText, string snippet = "") =>
        ExtractCode(subject, bodyText, bodyHtml: null, snippet: snippet);

    public static string ExtractCode(string subject, string bodyText, string? bodyHtml, string snippet = "")
    {
        string normSubj = NormalizeText(subject);
        string normBody = NormalizeText(bodyText);
        if (!string.IsNullOrWhiteSpace(normBody))
        {
            string candidate = Scan(normSubj, normBody);
            if (!string.IsNullOrEmpty(candidate))
                return candidate;
        }

        if (!string.IsNullOrWhiteSpace(bodyHtml))
        {
            string htmlPlain = NormalizeText(StripHtmlToPlainText(bodyHtml));
            if (!string.IsNullOrWhiteSpace(htmlPlain))
            {
                string candidate = Scan(normSubj, htmlPlain);
                if (!string.IsNullOrEmpty(candidate))
                    return candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(snippet))
        {
            string candidate = Scan(normSubj, NormalizeText(snippet));
            if (!string.IsNullOrEmpty(candidate))
                return candidate;
        }

        return Scan(normSubj, string.Empty);
    }

    static string StripHtmlToPlainText(string html)
    {
        string cleaned = ScriptStyleBlockRegex().Replace(html, " ");
        cleaned = HtmlLineBreakTagRegex().Replace(cleaned, "\n");
        cleaned = HtmlTagStripRegex().Replace(cleaned, " ");
        return WebUtility.HtmlDecode(cleaned);
    }

    static string Scan(string subject, string body)
    {
        string combined = !string.IsNullOrEmpty(subject) && !string.IsNullOrEmpty(body)
            ? $"{subject}\n{body}"
            : !string.IsNullOrEmpty(body) ? body : subject;
        if (string.IsNullOrWhiteSpace(combined))
            return string.Empty;

        string maskedSubj = MaskNoise(subject);
        bool subjHasKw = FindKeywordSpans(maskedSubj).Count > 0;
        string masked = MaskNoise(combined);
        var spans = FindKeywordSpans(masked);
        return spans.Count == 0 && !subjHasKw ? string.Empty : PickBestCode(masked, spans, subjHasKw);
    }

    static string NormalizeText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        string t = raw.Length > MaxScanChars ? raw[..MaxScanChars] : raw;
        return t.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Replace('\u00A0', ' ');
    }

    static string MaskNoise(string input)
    {
        char[] chars = input.ToCharArray();
        void Blank(Regex re)
        {
            foreach (Match m in re.Matches(input))
            {
                for (int i = m.Index; i < m.Index + m.Length && i < chars.Length; i++)
                {
                    if (chars[i] != '\n')
                        chars[i] = ' ';
                }
            }
        }
        Blank(UrlRegex());
        Blank(EmailRegex());
        Blank(HexColorRegex());
        Blank(IsoDateRegex());
        Blank(SlashDateRegex());
        Blank(PhoneRegex());
        return new string(chars);
    }

    readonly record struct KeywordSpan(int Start, int End, int KwStart, int KwEnd, bool Strong);

    static List<KeywordSpan> FindKeywordSpans(string t)
    {
        var spans = new List<KeywordSpan>();
        foreach (Match m in KeywordRegex().Matches(t))
        {
            if (spans.Count >= 24)
                break;
            if (IsProductNameCode(t, m.Index, m.Value))
                continue;
            string low = m.Value.ToLowerInvariant();
            bool strong = low.Contains("one", StringComparison.Ordinal)
                         || low.Contains("passcode", StringComparison.Ordinal)
                         || low.Contains("otp", StringComparison.Ordinal)
                         || low.Contains("2fa", StringComparison.Ordinal)
                         || low.Contains("mfa", StringComparison.Ordinal)
                         || low.Contains("factor", StringComparison.Ordinal)
                         || low.Contains("verification", StringComparison.Ordinal)
                         || low.Contains("security", StringComparison.Ordinal)
                         || low.Contains("temporary", StringComparison.Ordinal)
                         || low.Contains("authentication", StringComparison.Ordinal)
                         || low.Contains("login", StringComparison.Ordinal)
                         || low.Contains("sign-in", StringComparison.Ordinal)
                         || low.Contains("sign in", StringComparison.Ordinal);

            spans.Add(new KeywordSpan(
                Math.Max(0, m.Index - NearBefore),
                Math.Min(t.Length, m.Index + m.Length + NearAfter),
                m.Index,
                m.Index + m.Length,
                strong));
        }
        return spans;
    }

    static bool IsProductNameCode(string t, int at, string word)
    {
        if (!word.Equals("code", StringComparison.OrdinalIgnoreCase))
            return false;
        int sliceStart = Math.Max(0, at - 24);
        string before = t[sliceStart..at];
        var m = PrevWordRegex().Match(before);
        if (!m.Success)
            return false;
        string prev = m.Groups[1].Value;
        if (RejectedPrefixWords.Contains(prev))
            return true;
        return word.Length > 0 && char.IsUpper(word[0]) && CapWordRegex().IsMatch(prev) && !AuthPrefixRegex().IsMatch(prev);
    }

    static bool IsRejectedAround(string t, int start, int end)
    {
        if (start > 0)
        {
            char prev = t[start - 1];
            if (prev is '$' or '€' or '£' or '¥' or '+' or '(')
                return true;
            if (prev == '.' && start >= 2 && char.IsAsciiDigit(t[start - 2]))
                return true;
        }
        if (end < t.Length)
        {
            string tail = t[end..Math.Min(t.Length, end + 12)];
            if (UnitSuffixRegex().IsMatch(tail))
                return true;
            if (tail.StartsWith('.') && tail.Length >= 2 && char.IsAsciiDigit(tail[1]))
                return true;
        }
        int lbStart = Math.Max(0, start - 28);
        return NonOtpPrefixRegex().IsMatch(t[lbStart..start]);
    }

    static bool IsStandaloneLine(string t, int start, int end)
    {
        int ls = start;
        while (ls > 0 && t[ls - 1] != '\n') ls--;
        int le = end;
        while (le < t.Length && t[le] != '\n') le++;
        return string.IsNullOrWhiteSpace(t[ls..start]) && string.IsNullOrWhiteSpace(t[end..le]);
    }

    static int ScoreCandidate(string t, string code, int start, int end, List<KeywordSpan> spans, bool subjHasKw, bool isNumeric)
    {
        int bestDist = 10000;
        bool afterKw = false;
        bool nearStrong = false;
        foreach (var sp in spans)
        {
            if (start >= sp.Start && start < sp.End)
            {
                int dist = 0;
                if (start >= sp.KwEnd) { dist = start - sp.KwEnd; afterKw = true; }
                else if (end <= sp.KwStart)
                {
                    dist = sp.KwStart - end;
                }

                if (dist < bestDist) { bestDist = dist; nearStrong = sp.Strong; }
                else if (dist == bestDist && sp.Strong)
                {
                    nearStrong = true;
                }
            }
        }
        int score = (isNumeric ? 40 : 0) + (nearStrong ? 25 : 0) + (subjHasKw ? 10 : 0) + (afterKw ? 12 : 0) + (IsStandaloneLine(t, start, end) ? 20 : 0);
        score += code.Length switch { 6 => 18, 5 or 7 or 8 => 10, 4 => 4, _ => 0 };
        score += Math.Max(0, 30 - (bestDist / 4));
        return score;
    }

    static string PickBestCode(string t, List<KeywordSpan> spans, bool subjHasKw)
    {
        var candidates = new List<(string Code, int Score, int Pos)>();
        foreach (Match m in NumericCodeRegex().Matches(t))
        {
            var g = m.Groups[1];
            bool inside = spans.Any(sp => g.Index >= sp.Start && g.Index < sp.End);
            bool standalone = IsStandaloneLine(t, g.Index, g.Index + g.Length);
            if (!inside && !(subjHasKw && standalone))
                continue;
            if (IsRejectedAround(t, g.Index, g.Index + g.Length))
                continue;

            string value = LeadLetterRegex().Replace(g.Value, string.Empty);
            value = SepRegex().Replace(value, string.Empty);
            if (value.Length is < 4 or > 8 || YearRegex().IsMatch(value))
                continue;

            candidates.Add((value, ScoreCandidate(t, value, g.Index, g.Index + g.Length, spans, subjHasKw, true), g.Index));
        }

        if (candidates.Count > 0)
            return candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Pos).First().Code;

        if (spans.Count == 0)
            return string.Empty;

        foreach (Match m in AlnumCodeRegex().Matches(t))
        {
            var g = m.Groups[1];
            if (!spans.Any(sp => g.Index >= sp.Start && g.Index < sp.End))
                continue;
            if (IsRejectedAround(t, g.Index, g.Index + g.Length))
                continue;
            string raw = g.Value;
            if (!raw.Any(char.IsAsciiDigit) || !raw.Any(c => c is >= 'A' and <= 'Z'))
                continue;
            candidates.Add((raw, ScoreCandidate(t, raw, g.Index, g.Index + g.Length, spans, subjHasKw, false), g.Index));
        }

        return candidates.Count > 0
            ? candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Pos).First().Code
            : string.Empty;
    }

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex UrlRegex();
    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)] private static partial Regex EmailRegex();
    [GeneratedRegex(@"#[0-9A-Fa-f]{6}\b", RegexOptions.CultureInvariant)] private static partial Regex HexColorRegex();
    [GeneratedRegex(@"\b(?:19|20)\d{2}[-/]\d{1,2}[-/]\d{1,2}\b", RegexOptions.CultureInvariant)] private static partial Regex IsoDateRegex();
    [GeneratedRegex(@"\b\d{1,2}/\d{1,2}/(?:19|20)\d{2}\b", RegexOptions.CultureInvariant)] private static partial Regex SlashDateRegex();
    [GeneratedRegex(@"(?:\+\d{1,3}[\s.-]?)?(?:\(\d{3}\)|\b\d{3})[\s.-]\d{3}[\s.-]\d{4}\b", RegexOptions.CultureInvariant)] private static partial Regex PhoneRegex();
    [GeneratedRegex(@"\b(?:one[\s-]?time[\s-]?(?:pass)?(?:code|password|pin)|verification[\s-]?code|security[\s-]?code|authentication[\s-]?code|login[\s-]?code|sign[\s-]?in[\s-]?code|access[\s-]?code|confirmation[\s-]?code|temporary[\s-]?(?:pass)?(?:code|password|pin)|two[\s-]?factor|multi[\s-]?factor|multifactor|security[\s-]?key|passcode|one[\s-]?time|verification|verify|otp|2fa|mfa|pin|code)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex KeywordRegex();
    [GeneratedRegex(@"([A-Za-z][\w.-]*)\s+$", RegexOptions.CultureInvariant)] private static partial Regex PrevWordRegex();
    [GeneratedRegex(@"^(?:[A-Z][a-z]+|[A-Z]{2,})$", RegexOptions.CultureInvariant)] private static partial Regex CapWordRegex();
    [GeneratedRegex(@"^(?:one|time|otp|verification|verify|passcode|pin|2fa|mfa|security|login|access|auth|authentication|confirmation|confirm|temporary|temp|recovery|backup|reset)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex AuthPrefixRegex();
    [GeneratedRegex(@"^\s*(?:%|px\b|pt\b|em\b|rem\b|ms\b|kb\b|mb\b|gb\b|tb\b|am\b|pm\b|usd\b|eur\b|gbp\b|cad\b|aud\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex UnitSuffixRegex();
    [GeneratedRegex(@"\b(?:order|invoice|receipt|ticket|case|claim|account|policy|member|customer|reference|ref|booking|reservation|flight|tracking|shipment|zip|postal|po\s+box|p\.o\.\s*box|suite|ste|apt|unit|ext|phone|tel|fax|call|dial|usd|total|amount|balance|promo|coupon|discount)\s*(?:#|no\.?|num(?:ber)?)?\s*:?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex NonOtpPrefixRegex();
    [GeneratedRegex(@"(?:^|[^\w-])((?:[A-Za-z]-)?\d{2,4}[ \t-]\d{2,5}|(?:[A-Za-z]-)?\d{4,8})(?![\w-])", RegexOptions.CultureInvariant)] private static partial Regex NumericCodeRegex();
    [GeneratedRegex(@"^[A-Za-z]-", RegexOptions.CultureInvariant)] private static partial Regex LeadLetterRegex();
    [GeneratedRegex(@"[\s-]", RegexOptions.CultureInvariant)] private static partial Regex SepRegex();
    [GeneratedRegex(@"^(?:19|20)\d\d$", RegexOptions.CultureInvariant)] private static partial Regex YearRegex();
    [GeneratedRegex(@"<(?:script|style)\b[^>]*>.*?</(?:script|style)>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)] private static partial Regex ScriptStyleBlockRegex();
    [GeneratedRegex(@"</?(?:br|p|div|tr|td|li|h[1-6])\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex HtmlLineBreakTagRegex();
    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)] private static partial Regex HtmlTagStripRegex();
    [GeneratedRegex(@"(?:^|[^\w-])([A-Z0-9]{5,8})(?![\w-])", RegexOptions.CultureInvariant)] private static partial Regex AlnumCodeRegex();
}

public sealed class OtpLens : IBuiltInLens
{
    public const string LensId = "builtin.otp";
    public string Id => LensId;
    public string Name => "OTP Verification Code";
    public LensSpec Spec { get; }
    public string SpecYaml { get; }

    public OtpLens()
    {
        Spec = new LensSpec
        {
            Id = LensId,
            Name = Name,
            Description = "Detects one-time login/verification codes while filtering order numbers, dates, prices, and product names.",
            AnnotationNamespace = "otp",
            MatchQuery = "verification OR code OR otp OR passcode",
            RegexExtractors =
            [
                new RegexExtractorSpec { Field = "code", Source = "body", Pattern = @"(?:code|otp|passcode)[^\dA-Z]{0,24}([A-Z0-9]{4,8})", Group = 1, ValueType = "string" }
            ],
            ListChipTemplate = "OTP {{code}}",
            Card = new CardTemplateSpec
            {
                Title = "Verification code",
                Badge = "OTP",
                Severity = "info",
                Fields = [new CardFieldSpec { Label = "Code", Template = "{{code}}" }],
                Actions =
                [
                    new CardActionSpec { Label = "Copy code", Action = "copy", Params = new() { ["value"] = "{{code}}" } },
                    new CardActionSpec { Label = "Copy Code and Delete Email", Action = "copy_and_trash", Params = new() { ["value"] = "{{code}}" } }
                ]
            }
        };
        SpecYaml = WorkspaceSpecCodec.SerializeYaml(new WorkspaceSpec { Lenses = [Spec], DeclaredCapabilities = ["read:mail", "write:annotations"] });
    }

    public LensEvaluationResult Evaluate(MessageRecord message)
    {
        string code = OtpLensDetector.ExtractCode(message.Subject, message.BodyText, message.BodyHtml, message.Snippet);
        return string.IsNullOrEmpty(code)
            ? new LensEvaluationResult(Id, message.Id, false, new Dictionary<string, string>())
            : new LensEvaluationResult(
            LensId: Id,
            MessageId: message.Id,
            Matched: true,
            Fields: new Dictionary<string, string>(StringComparer.Ordinal) { ["code"] = code },
            FieldTypes: new Dictionary<string, string>(StringComparer.Ordinal) { ["code"] = "string" });
    }
}

public sealed partial class IcsInviteLens : IBuiltInLens
{
    public const string LensId = "builtin.ics-invite";
    public string Id => LensId;
    public string Name => "Calendar Invite (.ics)";
    public LensSpec Spec { get; }
    public string SpecYaml { get; }

    public IcsInviteLens()
    {
        Spec = new LensSpec
        {
            Id = LensId,
            Name = Name,
            Description = "Extracts RFC 5545 VEVENT details from calendar invite attachments or message bodies and exposes Accept/Tentative/Decline actions.",
            AnnotationNamespace = "ics_invite",
            MatchQuery = "has:attachment OR invitation",
            RegexExtractors =
            [
                new RegexExtractorSpec { Field = "summary", Source = "body", Pattern = @"^SUMMARY:(.+)$", Group = 1, ValueType = "string" },
                new RegexExtractorSpec { Field = "location", Source = "body", Pattern = @"^LOCATION:(.+)$", Group = 1, ValueType = "string" }
            ],
            ListChipTemplate = "Invite: {{title}}",
            Card = new CardTemplateSpec
            {
                Title = "{{title}}",
                Subtitle = "{{location}}",
                Badge = "INVITE",
                Severity = "info",
                Fields =
                [
                    new CardFieldSpec { Label = "When", Template = "{{start}}" },
                    new CardFieldSpec { Label = "Location", Template = "{{location}}" },
                    new CardFieldSpec { Label = "Organizer", Template = "{{organizer}}" }
                ],
                Actions =
                [
                    new CardActionSpec { Label = "Accept", Action = "rsvp", Params = new() { ["status"] = "ACCEPTED" } },
                    new CardActionSpec { Label = "Tentative", Action = "rsvp", Params = new() { ["status"] = "TENTATIVE" } },
                    new CardActionSpec { Label = "Decline", Action = "rsvp", Params = new() { ["status"] = "DECLINED" } }
                ]
            }
        };
        SpecYaml = WorkspaceSpecCodec.SerializeYaml(new WorkspaceSpec { Lenses = [Spec], DeclaredCapabilities = ["read:mail", "write:annotations"] });
    }

    public LensEvaluationResult Evaluate(MessageRecord message)
    {
        bool hasIcsAttachment = message.Attachments.Any(a =>
            a.Filename.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)
            || a.MimeType.Contains("text/calendar", StringComparison.OrdinalIgnoreCase));
        bool bodyHasVevent = (message.BodyText ?? string.Empty).Contains("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase);

        if (!hasIcsAttachment && !bodyHasVevent)
            return new LensEvaluationResult(Id, message.Id, false, new Dictionary<string, string>());

        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["has_attachment"] = hasIcsAttachment ? "true" : "false"
        };
        var types = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["has_attachment"] = "bool"
        };

        if (bodyHasVevent)
        {
            string body = message.BodyText ?? string.Empty;
            SetIfMatch(fields, "uid", UidRegex().Match(body));
            SetIfMatch(fields, "title", SummaryRegex().Match(body));
            SetIfMatch(fields, "start", DtStartRegex().Match(body));
            SetIfMatch(fields, "end", DtEndRegex().Match(body));
            SetIfMatch(fields, "location", LocationRegex().Match(body));
            SetIfMatch(fields, "organizer", OrganizerRegex().Match(body));
            SetIfMatch(fields, "rrule", RRuleRegex().Match(body));
        }

        if (!fields.ContainsKey("title"))
            fields["title"] = message.Subject.Replace("Invitation:", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

        return new LensEvaluationResult(Id, message.Id, true, fields, types);
    }

    static void SetIfMatch(Dictionary<string, string> fields, string key, Match m)
    {
        if (m.Success)
            fields[key] = m.Groups[1].Value.Trim();
    }

    [GeneratedRegex(@"(?:^|\n)UID:([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex UidRegex();
    [GeneratedRegex(@"(?:^|\n)SUMMARY:([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex SummaryRegex();
    [GeneratedRegex(@"(?:^|\n)DTSTART(?:;[^:]*)?:([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DtStartRegex();
    [GeneratedRegex(@"(?:^|\n)DTEND(?:;[^:]*)?:([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DtEndRegex();
    [GeneratedRegex(@"(?:^|\n)LOCATION:([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex LocationRegex();
    [GeneratedRegex(@"(?:^|\n)ORGANIZER(?:;[^:]*)?:(?:mailto:)?([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex OrganizerRegex();
    [GeneratedRegex(@"(?:^|\n)RRULE:([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex RRuleRegex();
}

public sealed partial class ScamCheckLens : IBuiltInLens
{
    public const string LensId = "builtin.scam-check";
    public string Id => LensId;
    public string Name => "Scam Check";
    public LensSpec Spec { get; }
    public string SpecYaml { get; }

    public ScamCheckLens()
    {
        Spec = new LensSpec
        {
            Id = LensId,
            Name = Name,
            Description = "Flags authentication failures, gift-card/wire fraud language, urgency cues, and elevated local scam scores.",
            AnnotationNamespace = "scam_check",
            MatchQuery = "scam.score:>=25",
            RegexExtractors =
            [
                new RegexExtractorSpec { Field = "auth_fail", Source = "body", Pattern = @"(dmarc=fail|spf=fail|dkim=fail)", Group = 1, ValueType = "string" }
            ],
            ListChipTemplate = "Scam {{score}}",
            Card = new CardTemplateSpec
            {
                Title = "Scam Shield Warning",
                Subtitle = "{{risk_level}}",
                Badge = "SCAM CHECK",
                Severity = "warning",
                Fields =
                [
                    new CardFieldSpec { Label = "Score", Template = "{{score}}/100" },
                    new CardFieldSpec { Label = "Flags", Template = "{{flags}}" }
                ],
                Actions =
                [
                    new CardActionSpec { Label = "Mark safe", Action = "scam_verdict", Params = new() { ["verdict"] = "safe" } },
                    new CardActionSpec { Label = "Block sender", Action = "block_sender" }
                ]
            }
        };
        SpecYaml = WorkspaceSpecCodec.SerializeYaml(new WorkspaceSpec { Lenses = [Spec], DeclaredCapabilities = ["read:mail", "write:annotations"] });
    }

    public LensEvaluationResult Evaluate(MessageRecord message)
    {
        int score = message.LocalScamScore;
        var flags = new List<string>();

        var auth = ScamShieldEngine.ParseAuthenticationResults(message.AuthResults);
        if (auth.DmarcFailed) { score = Math.Max(score, score + 30); flags.Add("dmarc_fail"); }
        if (auth.SpfFailed) { score = Math.Max(score, score + 20); flags.Add("spf_fail"); }
        if (auth.DkimFailed) { score = Math.Max(score, score + 20); flags.Add("dkim_fail"); }

        string hay = $"{message.Subject}\n{message.BodyText}".ToLowerInvariant();
        if (GiftRegex().IsMatch(hay)) { score += 40; flags.Add("gift_card_language"); }
        if (WireRegex().IsMatch(hay)) { score += 25; flags.Add("wire_crypto_language"); }
        if (UrgencyRegex().IsMatch(hay)) { score += 20; flags.Add("urgency_language"); }
        if (message.From.Email.Contains("xn--", StringComparison.OrdinalIgnoreCase)) { score += 35; flags.Add("punycode_domain"); }

        score = Math.Clamp(score, 0, 100);
        if (score < 25)
            return new LensEvaluationResult(Id, message.Id, false, new Dictionary<string, string>());

        string riskLevel = score >= 60 ? "likely_scam" : "suspicious";
        return new LensEvaluationResult(
            LensId: Id,
            MessageId: message.Id,
            Matched: true,
            Fields: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["score"] = score.ToString(CultureInfo.InvariantCulture),
                ["risk_level"] = riskLevel,
                ["flags"] = string.Join(", ", flags)
            },
            FieldTypes: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["score"] = "number",
                ["risk_level"] = "string",
                ["flags"] = "string"
            });
    }

    [GeneratedRegex(@"\b(apple gift cards?|gift cards?|gift vouchers?|steam cards?|google play cards?)\b", RegexOptions.CultureInvariant)] private static partial Regex GiftRegex();
    [GeneratedRegex(@"\b(wire transfer|western union|send bitcoin|crypto wallet|urgent payment)\b", RegexOptions.CultureInvariant)] private static partial Regex WireRegex();
    [GeneratedRegex(@"\b(keep this confidential|in a meeting right now|account will be suspended|verify your account immediately)\b", RegexOptions.CultureInvariant)] private static partial Regex UrgencyRegex();
}

public sealed partial class NewsletterLens : IBuiltInLens
{
    public const string LensId = "builtin.newsletter";
    public string Id => LensId;
    public string Name => "Newsletter / Digest";
    public LensSpec Spec { get; }
    public string SpecYaml { get; }

    public NewsletterLens()
    {
        Spec = new LensSpec
        {
            Id = LensId,
            Name = Name,
            Description = "Identifies newsletters and recurring digests via List-Unsubscribe headers and cadence cues.",
            AnnotationNamespace = "newsletter",
            MatchQuery = "has:unsubscribe",
            RegexExtractors =
            [
                new RegexExtractorSpec { Field = "issue", Source = "subject", Pattern = @"#(\d+)", Group = 1, ValueType = "number" }
            ],
            ListChipTemplate = "Newsletter",
            Card = new CardTemplateSpec
            {
                Title = "Newsletter",
                Subtitle = "{{sender_domain}}",
                Badge = "DIGEST",
                Severity = "neutral",
                Fields =
                [
                    new CardFieldSpec { Label = "Sender domain", Template = "{{sender_domain}}" },
                    new CardFieldSpec { Label = "Cadence", Template = "{{cadence_hint}}" }
                ],
                Actions =
                [
                    new CardActionSpec { Label = "Unsubscribe", Action = "unsubscribe" },
                    new CardActionSpec { Label = "Keep in Feed", Action = "label", Params = new() { ["label"] = "Feed" } }
                ]
            }
        };
        SpecYaml = WorkspaceSpecCodec.SerializeYaml(new WorkspaceSpec { Lenses = [Spec], DeclaredCapabilities = ["read:mail", "write:annotations"] });
    }

    public LensEvaluationResult Evaluate(MessageRecord message)
    {
        // Only treat a message as a newsletter/digest when it actually carries a List-Unsubscribe
        // header, preventing noisy false positives on transactional emails (receipts, billing,
        // shipping notifications) whose footers merely mention "manage preferences" or "unsubscribe".
        if (!message.HasListUnsubscribe)
            return new LensEvaluationResult(Id, message.Id, false, new Dictionary<string, string>());

        string subjAndBody = $"{message.Subject}\n{message.BodyText}";
        string senderDom = DomainIntelChecker.RegistrableDomain(message.From.Email);
        var cadence = CadenceRegex().Match(subjAndBody);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sender_domain"] = senderDom,
            ["has_unsubscribe"] = "true",
            ["cadence_hint"] = cadence.Success ? cadence.Groups[1].Value.ToLowerInvariant() : "newsletter"
        };
        var issue = IssueRegex().Match(message.Subject ?? string.Empty);
        if (issue.Success)
            fields["issue"] = issue.Groups[1].Value;

        return new LensEvaluationResult(
            LensId: Id,
            MessageId: message.Id,
            Matched: true,
            Fields: fields,
            FieldTypes: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["has_unsubscribe"] = "bool",
                ["issue"] = "number"
            });
    }

    [GeneratedRegex(@"\b(daily|weekly|monthly|digest|roundup)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex CadenceRegex();
    [GeneratedRegex(@"#(\d+)", RegexOptions.CultureInvariant)] private static partial Regex IssueRegex();
}

public static class BuiltInLenses
{
    public static OtpLens Otp { get; } = new();
    public static IcsInviteLens IcsInvite { get; } = new();
    public static ScamCheckLens ScamCheck { get; } = new();
    public static NewsletterLens Newsletter { get; } = new();

    public static IReadOnlyList<IBuiltInLens> All { get; } = [Otp, IcsInvite, ScamCheck, Newsletter];

    public static IBuiltInLens? GetById(string id) =>
        All.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));

    public static string? GetSpecYaml(string id) =>
        GetById(id)?.SpecYaml;
}
