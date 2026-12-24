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
        return ResolveKanbanColumns(props, availableLabels: null);
    }

    public static bool IsLabelSourceKanban(IReadOnlyDictionary<string, object?>? props)
    {
        var source = GetString(props, "source");
        if (string.Equals(source, "labels", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "user_labels", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "userlabels", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (GetBool(props, "autoLabels", false) || GetBool(props, "dynamicLabels", false))
            return true;

        var groupBy = GetString(props, "groupBy");
        return string.Equals(groupBy, "label", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(groupBy, "labels", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildLabelQuery(string label)
    {
        var trimmed = (label ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return "in:inbox";
        if (trimmed.Any(char.IsWhiteSpace))
            return $"label:\"{trimmed.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        return $"label:{trimmed}";
    }

    public static IReadOnlyList<KanbanColumnConfig> ResolveKanbanColumns(
        IReadOnlyDictionary<string, object?>? props,
        IReadOnlyList<string>? availableLabels)
    {
        var result = new List<KanbanColumnConfig>();
        var unreadOnly = GetBool(props, "showUnreadOnly", false);
        string WithModifiers(string query)
        {
            var q = (query ?? string.Empty).Trim();
            if (unreadOnly && !q.Contains("unread:", StringComparison.OrdinalIgnoreCase))
                q = string.IsNullOrEmpty(q) ? "unread:true" : $"{q} unread:true";
            return string.IsNullOrEmpty(q) ? "in:inbox" : q;
        }

        var includeInbox = GetBool(props, "includeInbox", false);
        var includeUnlabeled = GetBool(props, "includeUnlabeled", false);
        var maxColumns = GetInt(props, "maxColumns", 0);

        // 1. Explicit columns (supports both { title, query } objects and plain label-name strings)
        if (props is not null && props.TryGetValue("columns", out var raw) && raw is IEnumerable items && raw is not string)
        {
            foreach (var item in items)
            {
                if (item is IDictionary dict)
                {
                    var labelProp = GetDictString(dict, "label", string.Empty).Trim();
                    var title = GetDictString(dict, "title",
                        GetDictString(dict, "name",
                            !string.IsNullOrEmpty(labelProp) ? labelProp : "Column"));
                    var query = GetDictString(dict, "query",
                        !string.IsNullOrEmpty(labelProp) ? BuildLabelQuery(labelProp) : "in:inbox");
                    result.Add(new KanbanColumnConfig(title, WithModifiers(query)));
                }
                else if (item is string str && !string.IsNullOrWhiteSpace(str))
                {
                    var trimmed = str.Trim();
                    if (trimmed.Contains(':', StringComparison.Ordinal))
                    {
                        var colon = trimmed.IndexOf(':');
                        var title = trimmed[(colon + 1)..].Trim().Trim('"');
                        result.Add(new KanbanColumnConfig(string.IsNullOrWhiteSpace(title) ? trimmed : title, WithModifiers(trimmed)));
                    }
                    else if (string.Equals(trimmed, "Inbox", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(new KanbanColumnConfig("Inbox", WithModifiers("in:inbox")));
                    }
                    else if (string.Equals(trimmed, "Unlabeled", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(new KanbanColumnConfig("Unlabeled", WithModifiers("in:inbox -has:userlabels")));
                    }
                    else
                    {
                        result.Add(new KanbanColumnConfig(trimmed, WithModifiers(BuildLabelQuery(trimmed))));
                    }
                }
            }
        }

        // 2. Dynamic label swimlanes (TweetDeck-style): source: labels
        if (result.Count == 0 && IsLabelSourceKanban(props))
        {
            var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (includeInbox && seenTitles.Add("Inbox"))
                result.Add(new KanbanColumnConfig("Inbox", WithModifiers("in:inbox")));

            if (includeUnlabeled && seenTitles.Add("Unlabeled"))
                result.Add(new KanbanColumnConfig("Unlabeled", WithModifiers("in:inbox -has:userlabels")));

            var includeLabels = GetStringList(props, "includeLabels");
            var excludeLabels = new HashSet<string>(GetStringList(props, "excludeLabels"), StringComparer.OrdinalIgnoreCase);

            IEnumerable<string> labelCandidates;
            if (includeLabels.Count > 0)
            {
                labelCandidates = includeLabels;
            }
            else if (availableLabels is { Count: > 0 })
            {
                labelCandidates = availableLabels;
            }
            else
            {
                labelCandidates = [];
            }

            foreach (var rawLabel in labelCandidates)
            {
                var lbl = rawLabel?.Trim() ?? string.Empty;
                if (lbl.Length == 0 || excludeLabels.Contains(lbl))
                    continue;
                if (!seenTitles.Add(lbl))
                    continue;
                result.Add(new KanbanColumnConfig(lbl, WithModifiers(BuildLabelQuery(lbl))));
            }

            if (result.Count == 0)
            {
                result.Add(new KanbanColumnConfig("Inbox", WithModifiers("in:inbox")));
                result.Add(new KanbanColumnConfig("Unlabeled", WithModifiers("in:inbox -has:userlabels")));
                result.Add(new KanbanColumnConfig("Starred", WithModifiers("starred:true")));
            }
        }

        if (maxColumns > 0 && result.Count > maxColumns)
            result = result.Take(maxColumns).ToList();

        if (result.Count == 0)
        {
            result.Add(new KanbanColumnConfig("Needs Reply", WithModifiers("in:inbox unread:true")));
            result.Add(new KanbanColumnConfig("Starred", WithModifiers("starred:true")));
            result.Add(new KanbanColumnConfig("Archive", WithModifiers("in:archive")));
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
