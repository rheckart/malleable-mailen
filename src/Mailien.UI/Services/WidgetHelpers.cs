using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Mailien.UI.Services;

public static partial class WidgetHelpers
{
    public sealed record KanbanColumnConfig(string Title, string Query);

    [GeneratedRegex(@"\{\{\s*([a-zA-Z0-9_.-]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateTokenRegex();

    [GeneratedRegex(@"<\s*(script|iframe|object|embed|form|meta|link|base)\b[^>]*>.*?<\s*/\s*\1\s*>|<\s*(script|iframe|object|embed|form|meta|link|base)\b[^>]*/?>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousTagsRegex();

    [GeneratedRegex(@"\s+on[a-z0-9_-]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EventHandlerAttrRegex();

    [GeneratedRegex(@"(href|src|action)\s*=\s*([""']?)\s*(?:javascript|vbscript|data:text/html)\s*:[^""'>\s]*\2",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousUriAttrRegex();

    [GeneratedRegex(@"<img\b([^>]*?)\bsrc\s*=\s*([""'])(https?://[^""']+)\2([^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalImgRegex();

    public static string GetString(IReadOnlyDictionary<string, object?>? props, string key, string fallback = "")
    {
        if (props is null || !props.TryGetValue(key, out var raw) || raw is null)
            return fallback;
        return raw is string s ? s : Convert.ToString(raw, CultureInfo.InvariantCulture) ?? fallback;
    }

    public static bool GetBool(IReadOnlyDictionary<string, object?>? props, string key, bool fallback = false)
    {
        if (props is null || !props.TryGetValue(key, out var raw) || raw is null)
            return fallback;
        if (raw is bool b)
            return b;
        return bool.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), out var parsed) ? parsed : fallback;
    }

    public static int GetInt(IReadOnlyDictionary<string, object?>? props, string key, int fallback = 0)
    {
        if (props is null || !props.TryGetValue(key, out var raw) || raw is null)
            return fallback;
        if (raw is int i)
            return i;
        if (raw is long l)
            return (int)l;
        return int.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    public static IReadOnlyList<string> GetStringList(IReadOnlyDictionary<string, object?>? props, string key)
    {
        if (props is null || !props.TryGetValue(key, out var raw) || raw is null)
            return [];
        if (raw is string single)
            return string.IsNullOrWhiteSpace(single) ? [] : [single];
        if (raw is IEnumerable enumerable)
        {
            var list = new List<string>();
            foreach (var item in enumerable)
            {
                var text = Convert.ToString(item, CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(text))
                    list.Add(text);
            }
            return list;
        }
        return [];
    }

    public static IReadOnlyList<KanbanColumnConfig> GetKanbanColumns(IReadOnlyDictionary<string, object?>? props)
    {
        var result = new List<KanbanColumnConfig>();
        if (props is not null && props.TryGetValue("columns", out var raw) && raw is IEnumerable items && raw is not string)
        {
            foreach (var item in items)
            {
                if (item is IDictionary dict)
                {
                    string title = GetDictString(dict, "title", GetDictString(dict, "name", "Column"));
                    string query = GetDictString(dict, "query", "in:inbox");
                    result.Add(new KanbanColumnConfig(title, query));
                }
            }
        }

        if (result.Count == 0)
        {
            result.Add(new KanbanColumnConfig("Needs Reply", "in:inbox unread:true"));
            result.Add(new KanbanColumnConfig("Starred", "starred:true"));
            result.Add(new KanbanColumnConfig("Archive", "in:archive"));
        }

        return result;
    }

    public static string RenderTemplate(string? template, IReadOnlyDictionary<string, string>? fields)
    {
        if (string.IsNullOrEmpty(template))
            return string.Empty;
        if (fields is null || fields.Count == 0)
            return template;

        return TemplateTokenRegex().Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            return fields.TryGetValue(key, out var value) ? value : string.Empty;
        });
    }

    public static string FormatRelativeTime(DateTimeOffset timestamp, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var diff = now - timestamp;
        if (diff.TotalMinutes < 1) return "now";
        if (diff.TotalHours < 1) return $"{(int)diff.TotalMinutes}m";
        if (diff.TotalDays < 1) return $"{(int)diff.TotalHours}h";
        if (diff.TotalDays < 7) return $"{(int)diff.TotalDays}d";
        return timestamp.ToString("MMM d", CultureInfo.InvariantCulture);
    }

    public static (string Html, bool HasBlockedImages, IReadOnlyList<string> BlockedUrls) BasicSanitizeHtml(
        string html,
        bool allowRemoteImages)
    {
        if (string.IsNullOrEmpty(html))
            return (string.Empty, false, []);

        var cleaned = DangerousTagsRegex().Replace(html, string.Empty);
        cleaned = EventHandlerAttrRegex().Replace(cleaned, string.Empty);
        cleaned = DangerousUriAttrRegex().Replace(cleaned, "$1=\"#\"");

        var blocked = new List<string>();
        if (!allowRemoteImages)
        {
            cleaned = ExternalImgRegex().Replace(cleaned, m =>
            {
                var url = m.Groups[3].Value;
                if (!blocked.Contains(url, StringComparer.OrdinalIgnoreCase))
                    blocked.Add(url);
                return $"<span class=\"mln-blocked-img\" data-blocked-src=\"{System.Net.WebUtility.HtmlEncode(url)}\">[remote image blocked]</span>";
            });
        }

        return (cleaned, blocked.Count > 0, blocked);
    }

    private static string GetDictString(IDictionary dict, string key, string fallback)
    {
        foreach (DictionaryEntry entry in dict)
        {
            if (string.Equals(Convert.ToString(entry.Key, CultureInfo.InvariantCulture), key, StringComparison.OrdinalIgnoreCase))
                return Convert.ToString(entry.Value, CultureInfo.InvariantCulture) ?? fallback;
        }
        return fallback;
    }
}
