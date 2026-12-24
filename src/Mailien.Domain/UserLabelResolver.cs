namespace Mailien.Domain;

public sealed record UserLabelOption(string Id, string Name);

/// <summary>
/// Normalizes and identifies user-created labels/folders across Gmail and Fastmail (JMAP),
/// excluding system mailboxes and Gmail category tags.
/// </summary>
public static class UserLabelResolver
{
    private static readonly HashSet<string> SystemRolesAndLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "inbox",
        "sent",
        "draft",
        "drafts",
        "archive",
        "trash",
        "junk",
        "spam",
        "starred",
        "important",
        "unread",
        "chat",
        "snoozed",
        "scheduled",
        "all",
        "notes",
        "outbox",
        "\\inbox",
        "\\sent",
        "\\draft",
        "\\drafts",
        "\\trash",
        "\\junk",
        "\\spam",
        "\\starred",
        "\\important",
        "\\all",
        "\\flagged"
    };

    public static bool IsSystemOrCategoryLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return true;

        var trimmed = label.Trim();
        if (SystemRolesAndLabels.Contains(trimmed))
            return true;

        if (trimmed.StartsWith("CATEGORY_", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("category:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool IsUserLabel(string? label) => !IsSystemOrCategoryLabel(label);

    public static bool HasUserLabels(IEnumerable<string>? labels)
    {
        if (labels is null)
            return false;

        foreach (var label in labels)
        {
            if (IsUserLabel(label))
                return true;
        }

        return false;
    }

    public static bool IsInInbox(IEnumerable<string>? labels)
    {
        if (labels is null)
            return false;

        foreach (var label in labels)
        {
            if (string.Equals(label?.Trim(), "inbox", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(label?.Trim(), "\\inbox", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds a full hierarchical mailbox path (e.g. "Finance/Receipts") by walking ParentId links.
    /// </summary>
    public static string BuildMailboxPath(
        MailboxRecord mailbox,
        IReadOnlyDictionary<string, MailboxRecord> mailboxesById)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        ArgumentNullException.ThrowIfNull(mailboxesById);

        var segments = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        MailboxRecord? current = mailbox;

        while (current is not null && visited.Add(current.Id))
        {
            var seg = string.IsNullOrWhiteSpace(current.Name) ? current.Id : current.Name.Trim();
            segments.Add(seg);
            if (string.IsNullOrWhiteSpace(current.ParentId) ||
                !mailboxesById.TryGetValue(current.ParentId, out var parent))
            {
                break;
            }
            current = parent;
        }

        segments.Reverse();
        return string.Join('/', segments);
    }

    /// <summary>
    /// Returns all existing user-created labels/folders for an account, with full hierarchical names
    /// for nested mailboxes (Fastmail) and exact label names (Gmail), excluding all system/category labels.
    /// </summary>
    public static IReadOnlyList<UserLabelOption> ResolveUserLabels(IReadOnlyList<MailboxRecord> mailboxes)
    {
        if (mailboxes is null || mailboxes.Count == 0)
            return [];

        var byId = new Dictionary<string, MailboxRecord>(StringComparer.Ordinal);
        foreach (var mb in mailboxes)
        {
            if (!string.IsNullOrWhiteSpace(mb.Id))
                byId[mb.Id] = mb;
        }

        var results = new List<UserLabelOption>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mb in mailboxes)
        {
            if (!string.IsNullOrWhiteSpace(mb.Role))
                continue;

            var fullPath = BuildMailboxPath(mb, byId);
            if (IsSystemOrCategoryLabel(fullPath) || IsSystemOrCategoryLabel(mb.Id))
                continue;

            if (seenNames.Add(fullPath))
                results.Add(new UserLabelOption(mb.Id, fullPath));
        }

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return results;
    }

    /// <summary>
    /// Resolves a label name or ID against an account's mailboxes (matching ID, full hierarchical path, or leaf name).
    /// </summary>
    public static UserLabelOption? FindMatchingLabel(
        IReadOnlyList<MailboxRecord> mailboxes,
        string? labelNameOrId,
        bool userLabelsOnly = false)
    {
        if (mailboxes is null || mailboxes.Count == 0 || string.IsNullOrWhiteSpace(labelNameOrId))
            return null;

        var needle = labelNameOrId.Trim();
        var byId = mailboxes
            .Where(m => !string.IsNullOrWhiteSpace(m.Id))
            .GroupBy(m => m.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        IEnumerable<MailboxRecord> candidates = userLabelsOnly
            ? mailboxes.Where(m => string.IsNullOrWhiteSpace(m.Role) && !IsSystemOrCategoryLabel(m.Id))
            : mailboxes;

        // 1. Exact ID match
        foreach (var mb in candidates)
        {
            if (string.Equals(mb.Id, needle, StringComparison.Ordinal))
            {
                var path = string.IsNullOrWhiteSpace(mb.Role) ? BuildMailboxPath(mb, byId) : mb.Role!;
                if (!userLabelsOnly || IsUserLabel(path))
                    return new UserLabelOption(mb.Id, path);
            }
        }

        // 2. Full hierarchical path match (case-insensitive)
        foreach (var mb in candidates)
        {
            var path = string.IsNullOrWhiteSpace(mb.Role) ? BuildMailboxPath(mb, byId) : mb.Role!;
            if (string.Equals(path, needle, StringComparison.OrdinalIgnoreCase))
            {
                if (!userLabelsOnly || IsUserLabel(path))
                    return new UserLabelOption(mb.Id, path);
            }
        }

        // 3. Leaf name match (case-insensitive)
        foreach (var mb in candidates)
        {
            if (string.Equals(mb.Name?.Trim(), needle, StringComparison.OrdinalIgnoreCase))
            {
                var path = string.IsNullOrWhiteSpace(mb.Role) ? BuildMailboxPath(mb, byId) : mb.Role!;
                if (!userLabelsOnly || IsUserLabel(path))
                    return new UserLabelOption(mb.Id, path);
            }
        }

        return null;
    }
}
