using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mailien.Domain;

namespace Mailien.Providers;

public sealed record VCardTypedValue(string Value, string Label = "", bool IsPrimary = false);

public sealed record VCardData(
    string Uid,
    string DisplayName,
    string Version = "4.0",
    string GivenName = "",
    string FamilyName = "",
    string MiddleName = "",
    string Prefix = "",
    string Suffix = "",
    IReadOnlyList<VCardTypedValue>? Emails = null,
    IReadOnlyList<VCardTypedValue>? Phones = null,
    string Organization = "",
    string Title = "",
    string Note = "",
    string Birthday = "",
    IReadOnlyList<string>? Urls = null,
    IReadOnlyList<string>? Groups = null,
    string? PhotoBase64 = null);

public static partial class VCardCodec
{
    public static IReadOnlyList<VCardData> Parse(string vcf)
    {
        if (string.IsNullOrWhiteSpace(vcf))
            return [];

        var logicalLines = UnfoldByteLines(Encoding.UTF8.GetBytes(vcf.TrimStart('\uFEFF')));
        var cards = new List<VCardData>();
        bool inCard = false;

        string version = "3.0";
        string uid = string.Empty;
        string fn = string.Empty;
        string given = string.Empty;
        string family = string.Empty;
        string middle = string.Empty;
        string prefix = string.Empty;
        string suffix = string.Empty;
        string org = string.Empty;
        string title = string.Empty;
        string note = string.Empty;
        string bday = string.Empty;
        string? photo = null;
        var urls = new List<string>();
        var groups = new List<string>();
        var pendingEmails = new List<(VCardTypedValue Value, string Group, int PrefRank)>();
        var pendingPhones = new List<(VCardTypedValue Value, string Group, int PrefRank)>();
        var groupLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Reset()
        {
            version = "3.0";
            uid = string.Empty;
            fn = string.Empty;
            given = string.Empty;
            family = string.Empty;
            middle = string.Empty;
            prefix = string.Empty;
            suffix = string.Empty;
            org = string.Empty;
            title = string.Empty;
            note = string.Empty;
            bday = string.Empty;
            photo = null;
            urls = [];
            groups = [];
            pendingEmails = [];
            pendingPhones = [];
            groupLabels = [with(StringComparer.OrdinalIgnoreCase)];
        }

        foreach (byte[] rawLine in logicalLines)
        {
            var prop = ParseLine(rawLine);
            if (string.IsNullOrEmpty(prop.Name))
                continue;

            if (!inCard)
            {
                if (prop.Name == "BEGIN" && Encoding.UTF8.GetString(prop.RawValue).Trim().Equals("VCARD", StringComparison.OrdinalIgnoreCase))
                {
                    inCard = true;
                    Reset();
                }
                continue;
            }

            if (prop.Name == "END" && Encoding.UTF8.GetString(prop.RawValue).Trim().Equals("VCARD", StringComparison.OrdinalIgnoreCase))
            {
                var emails = FinalizeFields(pendingEmails, groupLabels);
                var phones = FinalizeFields(pendingPhones, groupLabels);
                string display = !string.IsNullOrWhiteSpace(fn)
                    ? fn
                    : string.Join(' ', new[] { given, family }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
                if (string.IsNullOrWhiteSpace(display) && emails.Count > 0)
                    display = emails[0].Value;

                cards.Add(new VCardData(
                    Uid: string.IsNullOrWhiteSpace(uid) ? Guid.NewGuid().ToString("N") : uid,
                    DisplayName: display,
                    Version: version,
                    GivenName: given,
                    FamilyName: family,
                    MiddleName: middle,
                    Prefix: prefix,
                    Suffix: suffix,
                    Emails: emails,
                    Phones: phones,
                    Organization: org,
                    Title: title,
                    Note: note,
                    Birthday: bday,
                    Urls: urls,
                    Groups: [.. groups.Distinct(StringComparer.OrdinalIgnoreCase)],
                    PhotoBase64: photo));
                inCard = false;
                continue;
            }

            bool isQp = prop.Encoding.Equals("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
            switch (prop.Name)
            {
                case "VERSION":
                    version = Encoding.UTF8.GetString(prop.RawValue).Trim();
                    break;
                case "UID":
                    uid = DecodeText(prop.RawValue, isQp, prop.Charset).Trim();
                    break;
                case "FN":
                    fn = DecodeText(prop.RawValue, isQp, prop.Charset).Trim();
                    break;
                case "N":
                    {
                        var parts = SplitUnquoted(prop.RawValue, (byte)';');
                        family = parts.Count > 0 ? DecodeText(parts[0], isQp, prop.Charset).Trim() : string.Empty;
                        given = parts.Count > 1 ? DecodeText(parts[1], isQp, prop.Charset).Trim() : string.Empty;
                        middle = parts.Count > 2 ? DecodeText(parts[2], isQp, prop.Charset).Trim() : string.Empty;
                        prefix = parts.Count > 3 ? DecodeText(parts[3], isQp, prop.Charset).Trim() : string.Empty;
                        suffix = parts.Count > 4 ? DecodeText(parts[4], isQp, prop.Charset).Trim() : string.Empty;
                        break;
                    }
                case "EMAIL":
                    {
                        string val = DecodeText(prop.RawValue, isQp, prop.Charset).Trim();
                        if (!string.IsNullOrEmpty(val))
                            pendingEmails.Add((new VCardTypedValue(val, SelectLabel(prop.Types), prop.HasPrefType), prop.Group, prop.PrefRank));
                        break;
                    }
                case "TEL":
                    {
                        string val = DecodeText(prop.RawValue, isQp, prop.Charset).Trim();
                        if (!string.IsNullOrEmpty(val))
                            pendingPhones.Add((new VCardTypedValue(val, SelectLabel(prop.Types), prop.HasPrefType), prop.Group, prop.PrefRank));
                        break;
                    }
                case "ORG":
                    org = string.Join(" — ", SplitUnquoted(prop.RawValue, (byte)';')
                        .Select(p => DecodeText(p, isQp, prop.Charset).Trim())
                        .Where(s => !string.IsNullOrEmpty(s)));
                    break;
                case "TITLE":
                    title = DecodeText(prop.RawValue, isQp, prop.Charset).Trim();
                    break;
                case "NOTE":
                    note = DecodeText(prop.RawValue, isQp, prop.Charset);
                    break;
                case "BDAY":
                    bday = NormalizeBirthday(DecodeText(prop.RawValue, isQp, prop.Charset));
                    break;
                case "URL":
                    {
                        string val = DecodeText(prop.RawValue, isQp, prop.Charset).Trim();
                        if (!string.IsNullOrEmpty(val))
                            urls.Add(val);
                        break;
                    }
                case "CATEGORIES":
                    {
                        foreach (byte[] p in SplitUnquoted(prop.RawValue, (byte)','))
                        {
                            string g = DecodeText(p, isQp, prop.Charset).Trim();
                            if (!string.IsNullOrEmpty(g))
                                groups.Add(g);
                        }
                        break;
                    }
                case "X-ABLABEL":
                    if (!string.IsNullOrEmpty(prop.Group))
                        groupLabels[prop.Group] = CleanAppleLabel(DecodeText(prop.RawValue, isQp, prop.Charset));
                    break;
                case "PHOTO":
                    {
                        string raw = Encoding.UTF8.GetString(prop.RawValue).Trim();
                        if (!string.IsNullOrEmpty(raw))
                            photo = raw;
                        break;
                    }

                default:
                    break;
            }
        }

        return cards;
    }

    public static IReadOnlyList<ContactRecord> ParseContacts(string vcf) =>
        [.. Parse(vcf).Select(ToContactRecord)];

    public static ContactRecord ToContactRecord(VCardData card) =>
        new(
            Id: card.Uid,
            DisplayName: card.DisplayName,
            Emails: [.. (card.Emails ?? []).Select(e => e.Value)],
            Groups: card.Groups ?? []);

    public static string Serialize(VCardData card, string version = "4.0")
    {
        ArgumentNullException.ThrowIfNull(card);
        bool isV4 = version.Trim().StartsWith('4');
        string v = isV4 ? "4.0" : "3.0";

        var sb = new StringBuilder();
        AppendFolded(sb, "BEGIN:VCARD");
        AppendFolded(sb, $"VERSION:{v}");
        AppendFolded(sb, $"UID:{EscapeValue(string.IsNullOrWhiteSpace(card.Uid) ? Guid.NewGuid().ToString("N") : card.Uid)}");
        AppendFolded(sb, $"FN:{EscapeValue(card.DisplayName)}");
        AppendFolded(sb, $"N:{EscapeValue(card.FamilyName)};{EscapeValue(card.GivenName)};{EscapeValue(card.MiddleName)};{EscapeValue(card.Prefix)};{EscapeValue(card.Suffix)}");

        if (card.Emails is { Count: > 0 })
        {
            int prefIdx = 1;
            foreach (var email in card.Emails)
            {
                if (string.IsNullOrWhiteSpace(email.Value))
                    continue;
                string typeParam = BuildTypeParam(email, isV4, ref prefIdx, defaultInternet: !isV4);
                AppendFolded(sb, $"EMAIL{typeParam}:{EscapeValue(email.Value.Trim())}");
            }
        }

        if (card.Phones is { Count: > 0 })
        {
            int prefIdx = 1;
            foreach (var phone in card.Phones)
            {
                if (string.IsNullOrWhiteSpace(phone.Value))
                    continue;
                string typeParam = BuildTypeParam(phone, isV4, ref prefIdx, defaultInternet: false);
                AppendFolded(sb, $"TEL{typeParam}:{EscapeValue(phone.Value.Trim())}");
            }
        }

        if (!string.IsNullOrWhiteSpace(card.Organization))
            AppendFolded(sb, $"ORG:{EscapeValue(card.Organization)}");
        if (!string.IsNullOrWhiteSpace(card.Title))
            AppendFolded(sb, $"TITLE:{EscapeValue(card.Title)}");
        if (!string.IsNullOrWhiteSpace(card.Note))
            AppendFolded(sb, $"NOTE:{EscapeValue(card.Note)}");
        if (!string.IsNullOrWhiteSpace(card.Birthday))
            AppendFolded(sb, $"BDAY:{card.Birthday.Trim()}");
        if (card.Urls is { Count: > 0 })
        {
            foreach (string url in card.Urls)
            {
                if (!string.IsNullOrWhiteSpace(url))
                    AppendFolded(sb, $"URL:{url.Trim()}");
            }
        }
        if (card.Groups is { Count: > 0 })
            AppendFolded(sb, $"CATEGORIES:{string.Join(',', card.Groups.Where(g => !string.IsNullOrWhiteSpace(g)).Select(EscapeValue))}");
        AppendFolded(sb, $"REV:{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmss'Z'}");
        AppendFolded(sb, "END:VCARD");
        return sb.ToString();
    }

    public static string SerializeContact(ContactRecord contact, string version = "4.0")
    {
        ArgumentNullException.ThrowIfNull(contact);
        string[] parts = contact.DisplayName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string given = parts.Length > 0 ? parts[0] : contact.DisplayName;
        string family = parts.Length > 1 ? parts[1] : string.Empty;
        var emails = contact.Emails
            .Select((e, i) => new VCardTypedValue(e, IsPrimary: i == 0))
            .ToList();
        return Serialize(new VCardData(
            Uid: contact.Id,
            DisplayName: contact.DisplayName,
            Version: version,
            GivenName: given,
            FamilyName: family,
            Emails: emails,
            Groups: contact.Groups), version);
    }

    public static string EscapeValue(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\')
            {
                _ = sb.Append("\\\\");
            }
            else if (c == '\r')
            {
                if (i + 1 < value.Length && value[i + 1] == '\n') i++;
                _ = sb.Append("\\n");
            }
            else if (c == '\n')
            {
                _ = sb.Append("\\n");
            }
            else if (c == ',')
            {
                _ = sb.Append("\\,");
            }
            else
            {
                _ = c == ';' ? sb.Append("\\;") : sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static string UnescapeValue(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                char next = value[i + 1];
                if (next is 'n' or 'N') { _ = sb.Append('\n'); i++; continue; }
                if (next is ',' or ';' or '\\') { _ = sb.Append(next); i++; continue; }
            }
            _ = sb.Append(value[i]);
        }
        return sb.ToString();
    }

    public static string FoldLine(string line, int maxOctets = 75) =>
        IcalCodec.FoldLine(line, maxOctets);

    static string BuildTypeParam(VCardTypedValue f, bool isV4, ref int prefIdx, bool defaultInternet)
    {
        var sb = new StringBuilder();
        string lbl = f.Label.Trim();
        if (isV4)
        {
            if (!string.IsNullOrEmpty(lbl))
                _ = sb.Append(CultureInfo.InvariantCulture, $";TYPE={lbl.ToLowerInvariant()}");
            if (f.IsPrimary)
                _ = sb.Append(CultureInfo.InvariantCulture, $";PREF={prefIdx++}");
        }
        else
        {
            var types = new List<string>();
            if (!string.IsNullOrEmpty(lbl))
                types.Add(lbl.ToUpperInvariant());
            else if (defaultInternet && !f.IsPrimary)
                types.Add("INTERNET");
            if (f.IsPrimary)
                types.Add("PREF");
            if (types.Count > 0)
                _ = sb.Append(CultureInfo.InvariantCulture, $";TYPE={string.Join(',', types)}");
        }
        return sb.ToString();
    }

    static void AppendFolded(StringBuilder sb, string line)
    {
        _ = sb.Append(FoldLine(line));
        _ = sb.Append("\r\n");
    }

    static List<VCardTypedValue> FinalizeFields(
        List<(VCardTypedValue Value, string Group, int PrefRank)> pending,
        Dictionary<string, string> groupLabels)
    {
        bool anyPrimary = false;
        int bestIdx = -1;
        int bestRank = int.MaxValue;
        for (int i = 0; i < pending.Count; i++)
        {
            var item = pending[i];
            if (string.IsNullOrEmpty(item.Value.Label) && !string.IsNullOrEmpty(item.Group) && groupLabels.TryGetValue(item.Group, out string? gl))
                item = (item.Value with { Label = gl }, item.Group, item.PrefRank);
            pending[i] = item;
            if (item.Value.IsPrimary)
                anyPrimary = true;
            if (item.PrefRank > 0 && item.PrefRank < bestRank)
            {
                bestRank = item.PrefRank;
                bestIdx = i;
            }
        }
        if (!anyPrimary && bestIdx >= 0)
            pending[bestIdx] = (pending[bestIdx].Value with { IsPrimary = true }, pending[bestIdx].Group, pending[bestIdx].PrefRank);
        return [.. pending.Select(p => p.Value)];
    }

    static List<byte[]> UnfoldByteLines(byte[] raw)
    {
        var phys = new List<byte[]>();
        int start = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] is (byte)'\r' or (byte)'\n')
            {
                phys.Add(raw[start..i]);
                if (raw[i] == (byte)'\r' && i + 1 < raw.Length && raw[i + 1] == (byte)'\n')
                    i++;
                start = i + 1;
            }
        }
        if (start < raw.Length)
            phys.Add(raw[start..]);

        var logical = new List<byte[]>();
        for (int i = 0; i < phys.Count; i++)
        {
            var cur = phys[i].ToList();
            while (i + 1 < phys.Count)
            {
                byte[] next = phys[i + 1];
                bool qpSoftBreak = IsQpHeader(cur) && cur.Count > 0 && cur[^1] == (byte)'=';
                if (next.Length > 0 && next[0] is (byte)' ' or (byte)'\t' && !qpSoftBreak)
                {
                    cur.AddRange(next.AsSpan(1));
                    i++;
                    continue;
                }
                if (qpSoftBreak)
                {
                    cur.RemoveAt(cur.Count - 1);
                    cur.AddRange(next);
                    i++;
                    continue;
                }
                break;
            }
            if (cur.Count > 0)
                logical.Add([.. cur]);
        }
        return logical;
    }

    static bool IsQpHeader(List<byte> line)
    {
        byte[] arr = [.. line];
        int colon = FindUnquotedColon(arr);
        return colon > 0 && Encoding.ASCII.GetString(arr, 0, colon).Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
    }

    static int FindUnquotedColon(byte[] line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == (byte)'"' && (i == 0 || line[i - 1] != (byte)'\\'))
                inQuotes = !inQuotes;
            else if (line[i] == (byte)':' && !inQuotes)
                return i;
        }
        return -1;
    }

    static List<byte[]> SplitUnquoted(byte[] data, byte sep)
    {
        var parts = new List<byte[]>();
        int start = 0;
        bool inQuotes = false;
        for (int i = 0; i < data.Length; i++)
        {
            byte c = data[i];
            if (c == (byte)'\\' && i + 1 < data.Length) { i++; continue; }
            if (c == (byte)'"')
            {
                inQuotes = !inQuotes;
            }
            else if (c == sep && !inQuotes)
            {
                parts.Add(data[start..i]);
                start = i + 1;
            }
        }
        parts.Add(data[start..]);
        return parts;
    }

    static string DecodeText(byte[] raw, bool isQp, string charset)
    {
        byte[] bytes = isQp ? DecodeQuotedPrintable(raw) : raw;
        string decoded = charset.Equals("iso-8859-1", StringComparison.OrdinalIgnoreCase)
            || charset.Equals("latin1", StringComparison.OrdinalIgnoreCase)
            ? Encoding.Latin1.GetString(bytes)
            : Encoding.UTF8.GetString(bytes);
        return UnescapeValue(decoded);
    }

    static byte[] DecodeQuotedPrintable(byte[] raw)
    {
        var outBytes = new List<byte>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'=' && i + 2 < raw.Length
                && TryHexDigit(raw[i + 1], out int hi)
                && TryHexDigit(raw[i + 2], out int lo))
            {
                outBytes.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else
            {
                outBytes.Add(raw[i]);
            }
        }
        return [.. outBytes];
    }

    static bool TryHexDigit(byte b, out int value)
    {
        if (b is >= (byte)'0' and <= (byte)'9') { value = b - '0'; return true; }
        if (b is >= (byte)'A' and <= (byte)'F') { value = b - 'A' + 10; return true; }
        if (b is >= (byte)'a' and <= (byte)'f') { value = b - 'a' + 10; return true; }
        value = 0;
        return false;
    }

    static string SelectLabel(List<string> types)
    {
        string fallback = string.Empty;
        foreach (string t in types)
        {
            string low = t.Trim().ToLowerInvariant();
            if (low.Length == 0 || low is "internet" or "pref")
                continue;
            if (low == "voice") { fallback = low; continue; }
            return low;
        }
        return fallback;
    }

    static string CleanAppleLabel(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("_$!<", StringComparison.Ordinal) && s.EndsWith(">!$_", StringComparison.Ordinal) && s.Length > 8)
            s = s[4..^4];
        return s.Trim().ToLowerInvariant();
    }

    static string NormalizeBirthday(string raw)
    {
        string s = raw.Trim();
        var m = FullDateRegex().Match(s);
        if (m.Success)
            return $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}";
        var ym = YearlessDateRegex().Match(s);
        return ym.Success ? $"--{ym.Groups[1].Value}-{ym.Groups[2].Value}" : s;
    }

    static ParsedProp ParseLine(byte[] line)
    {
        int colon = FindUnquotedColon(line);
        if (colon <= 0)
            return default;
        byte[] headerBytes = line[..colon];
        byte[] rawValue = line[(colon + 1)..];
        var segs = SplitUnquoted(headerBytes, (byte)';');
        if (segs.Count == 0)
            return default;

        string nameToken = Encoding.UTF8.GetString(segs[0]).Trim();
        int dot = nameToken.IndexOf('.');
        string group = dot >= 0 ? nameToken[..dot].Trim().ToLowerInvariant() : string.Empty;
        string name = (dot >= 0 ? nameToken[(dot + 1)..] : nameToken).Trim().ToUpperInvariant();
        var types = new List<string>();
        string encoding = string.Empty;
        string charset = string.Empty;
        int prefRank = -1;
        bool hasPref = false;

        for (int i = 1; i < segs.Count; i++)
        {
            string param = Encoding.UTF8.GetString(segs[i]).Trim();
            if (param.Length == 0)
                continue;
            int eq = param.IndexOf('=');
            if (eq < 0)
            {
                string bare = param.ToUpperInvariant();
                if (bare == "QUOTED-PRINTABLE") encoding = "QUOTED-PRINTABLE";
                else if (bare is "BASE64" or "B") encoding = "B";
                else if (bare == "PREF") hasPref = true;
                else types.Add(bare.ToLowerInvariant());
                continue;
            }
            string key = param[..eq].Trim().ToUpperInvariant();
            string val = param[(eq + 1)..].Trim().Trim('"');
            switch (key)
            {
                case "ENCODING": encoding = val.ToUpperInvariant(); break;
                case "CHARSET": charset = val; break;
                case "PREF":
                    if (int.TryParse(val, out int rank) && rank > 0)
                    {
                        prefRank = rank;
                        if (rank == 1) hasPref = true;
                    }
                    else if (val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPref = true;
                        prefRank = 1;
                    }
                    break;
                case "TYPE":
                    foreach (string tp in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        string clean = tp.Trim().Trim('"').ToLowerInvariant();
                        if (clean == "pref") hasPref = true;
                        else if (clean.Length > 0) types.Add(clean);
                    }
                    break;
                default:
                    break;
            }
        }

        return new ParsedProp(group, name, types, encoding, charset, prefRank, hasPref, rawValue);
    }

    readonly record struct ParsedProp(
        string Group,
        string Name,
        List<string> Types,
        string Encoding,
        string Charset,
        int PrefRank,
        bool HasPrefType,
        byte[] RawValue);

    [GeneratedRegex(@"^(\d{4})-?(\d{2})-?(\d{2})(?:T.*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex FullDateRegex();

    [GeneratedRegex(@"^--(\d{2})-?(\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex YearlessDateRegex();
}
