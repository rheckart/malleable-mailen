using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mailien.Domain;

namespace Mailien.Providers;

public class ProviderException(string message, Exception? innerException = null) : Exception(message, innerException)
{
}

public sealed class ProviderTransientException(string message, Exception? innerException = null) : ProviderException(message, innerException)
{
}

public sealed class ProviderAuthException(string message, Exception? innerException = null) : ProviderException(message, innerException)
{
}

public sealed class ProviderRejectedException(string message, Exception? innerException = null) : ProviderException(message, innerException)
{
}

static partial class ProviderHttpHelpers
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static bool IsLoopbackHost(Uri uri)
    {
        string host = uri.Host.ToLowerInvariant();
        return host is "127.0.0.1" or "::1" or "localhost";
    }

    public static bool IsSafeEndpointUrl(Uri? uri) => uri is not null && uri.IsAbsoluteUri
            && (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
               || (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && IsLoopbackHost(uri)));

    public static string ToBase64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static byte[] FromBase64Url(string input)
    {
        if (string.IsNullOrEmpty(input))
            return [];
        string normalized = input.Replace('-', '+').Replace('_', '/');
        switch (normalized.Length % 4)
        {
            case 2: normalized += "=="; break;
            case 3: normalized += "="; break;
            default:
                break;
        }
        return Convert.FromBase64String(normalized);
    }

    public static string UnfoldHeaderValue(string? raw) => string.IsNullOrEmpty(raw) ? string.Empty : HeaderFoldRegex().Replace(raw, " ").Trim();

    public static EmailAddress ParseSingleEmailAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new EmailAddress(string.Empty, string.Empty);

        string trimmed = raw.Trim();
        int lt = trimmed.LastIndexOf('<');
        int gt = trimmed.LastIndexOf('>');
        if (lt >= 0 && gt > lt)
        {
            string name = trimmed[..lt].Trim().Trim('"');
            string email = trimmed[(lt + 1)..gt].Trim();
            return new EmailAddress(name, email);
        }
        return new EmailAddress(string.Empty, trimmed.Trim('"'));
    }

    public static IReadOnlyList<EmailAddress> ParseEmailAddressList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var result = new List<EmailAddress>();
        var current = new StringBuilder();
        bool inQuotes = false;
        foreach (char ch in raw)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                _ = current.Append(ch);
            }
            else if (ch == ',' && !inQuotes)
            {
                var addr = ParseSingleEmailAddress(current.ToString());
                if (!string.IsNullOrWhiteSpace(addr.Email) || !string.IsNullOrWhiteSpace(addr.Name))
                    result.Add(addr);
                _ = current.Clear();
            }
            else
            {
                _ = current.Append(ch);
            }
        }
        var last = ParseSingleEmailAddress(current.ToString());
        if (!string.IsNullOrWhiteSpace(last.Email) || !string.IsNullOrWhiteSpace(last.Name))
            result.Add(last);
        return result;
    }

    public static IReadOnlyList<string> ExtractLinkHosts(string? text, string? html = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hosts = new List<string>();

        void Scan(string? input)
        {
            if (string.IsNullOrEmpty(input))
                return;
            foreach (Match m in UrlHostRegex().Matches(input))
            {
                string host = m.Groups[1].Value.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(host) && seen.Add(host) && hosts.Count < 32)
                    hosts.Add(host);
            }
        }

        Scan(html);
        Scan(text);
        return hosts;
    }

    public static string BuildSnippet(string? text, int maxChars = 160)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        string collapsed = WhitespaceRegex().Replace(text, " ").Trim();
        return collapsed.Length <= maxChars ? collapsed : collapsed[..maxChars].TrimEnd() + "…";
    }

    public static Exception ClassifyHttpError(HttpStatusCode status, string body, string providerName)
    {
        int code = (int)status;
        string detail = string.IsNullOrWhiteSpace(body) ? status.ToString() : body[..Math.Min(body.Length, 300)];
        if (status is HttpStatusCode.Unauthorized)
            return new ProviderAuthException($"{providerName} authentication failed ({code}): {detail}");
        if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
            || code >= 500)
        {
            return new ProviderTransientException($"{providerName} transient error ({code}): {detail}");
        }

        if (status is HttpStatusCode.Forbidden &&
            (body.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
             || body.Contains("userRateLimitExceeded", StringComparison.OrdinalIgnoreCase)
             || body.Contains("quotaExceeded", StringComparison.OrdinalIgnoreCase)))
        {
            return new ProviderTransientException($"{providerName} rate-limited ({code}): {detail}");
        }

        return status is HttpStatusCode.Forbidden
            ? new ProviderAuthException($"{providerName} access denied ({code}): {detail}")
            : new ProviderRejectedException($"{providerName} rejected request ({code}): {detail}");
    }

    [GeneratedRegex(@"\r?\n[ \t]+", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderFoldRegex();

    [GeneratedRegex(@"https?://([a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9-]+)+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlHostRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
