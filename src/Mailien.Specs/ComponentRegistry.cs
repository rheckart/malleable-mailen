using System.Globalization;
using System.Text;

namespace Mailien.Specs;

public sealed record ComponentDescriptor(string Name, string Description, IReadOnlyList<string> AllowedProps);

public static class ComponentRegistry
{
    static readonly Dictionary<string, ComponentDescriptor> ComponentsMap =
        new(StringComparer.Ordinal)
        {
            ["ScopeTree"] = new("ScopeTree", "Account, mailbox, label, and saved-perspective navigation tree.", ["showUnreadCounts", "showPerspectives", "collapsedGroups"]),
            ["QueryThreadList"] = new("QueryThreadList", "Reactive email thread list bound to a Mailien query.", ["query", "title", "sort", "showChips", "density", "groupBy"]),
            ["ThreadReader"] = new("ThreadReader", "Sandboxed HTML/text email thread reader with Lens cards.", ["showLenses", "remoteImages", "showHeaders", "slot"]),
            ["CalendarPane"] = new("CalendarPane", "Unified Day/Work Week/Week/Month/Agenda calendar view.", ["mode", "showDeduplicated", "compact"]),
            ["ContactsPane"] = new("ContactsPane", "Unified contacts directory and editor.", ["group", "query"]),
            ["CorrespondentDossier"] = new("CorrespondentDossier", "Side dossier showing sender history, next meeting, contact card, and domain intel.", ["showMeetings", "showDomainIntel", "showThreads"]),
            ["KanbanBoard"] = new(
                "KanbanBoard",
                "Multi-column TweetDeck / Kanban swimlane board driven by Mailien queries or dynamically by user labels.",
                ["title", "source", "columns", "includeInbox", "includeUnlabeled", "includeLabels", "excludeLabels", "maxColumns", "columnWidth", "sort", "showChips", "showUnreadOnly"]),
            ["AnnotationTable"] = new("AnnotationTable", "Tabular view over structured Lens annotations.", ["namespace", "columns", "query", "sortBy"]),
            ["DigestPanel"] = new("DigestPanel", "Time-windowed summary panel for newsletters, receipts, or overnight alerts.", ["title", "since", "query", "groupBy"]),
            ["CardRail"] = new("CardRail", "Compact vertical rail of active Lens cards and actionable items.", ["namespaces", "limit"]),
            ["ComposePane"] = new("ComposePane", "Inline or pinned message composer.", ["mode", "template"]),
            ["ScamFeed"] = new("ScamFeed", "Security triage feed showing flagged messages, domain age, and AI verdicts.", ["minScore", "includeTrusted"]),
            ["AiSculptorDrawer"] = new("AiSculptorDrawer", "In-place natural-language workspace sculpting drawer.", ["defaultOpen", "position"])
        };

    public static IReadOnlyDictionary<string, ComponentDescriptor> Components => ComponentsMap;

    public static readonly IReadOnlySet<string> LayoutTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "split", "stack", "tabs", "grid", "drawer"
    };

    public static readonly IReadOnlySet<string> LayoutDirections = new HashSet<string>(StringComparer.Ordinal)
    {
        "horizontal", "vertical"
    };

    public static readonly IReadOnlySet<string> Breakpoints = new HashSet<string>(StringComparer.Ordinal)
    {
        "all", "desktop", "mobile"
    };

    public static readonly IReadOnlySet<string> ThemeSources = new HashSet<string>(StringComparer.Ordinal)
    {
        "omarchy", "system", "custom"
    };

    public static readonly IReadOnlySet<string> ThemeDensities = new HashSet<string>(StringComparer.Ordinal)
    {
        "compact", "comfortable", "spacious"
    };

    public static readonly IReadOnlySet<string> Events = new HashSet<string>(StringComparer.Ordinal)
    {
        "message.received",
        "message.opened",
        "message.sent",
        "thread.labeled",
        "thread.idle",
        "calendar.reminder",
        "scam.flagged",
        "schedule.cron"
    };

    public static readonly IReadOnlySet<string> RunOnTargets = new HashSet<string>(StringComparer.Ordinal)
    {
        "desktop", "server", "both"
    };

    public static readonly IReadOnlySet<string> ActionTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "label",
        "remove_label",
        "classify_labels",
        "archive",
        "trash",
        "star",
        "mark_read",
        "mark_unread",
        "snooze",
        "notify",
        "notify_urgent",
        "suppress_notification",
        "add_scam_score",
        "escalate_ai",
        "extract",
        "webhook",
        "run_macro"
    };

    public static readonly IReadOnlySet<string> ExtractorSources = new HashSet<string>(StringComparer.Ordinal)
    {
        "subject", "body", "from"
    };

    public static readonly IReadOnlySet<string> ExtractorValueTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "string", "number", "date"
    };

    public static readonly IReadOnlySet<string> McpExportKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "resource", "tool", "prompt"
    };

    public static bool TryGetComponent(string? name, out ComponentDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            descriptor = null;
            return false;
        }
        return ComponentsMap.TryGetValue(name, out descriptor);
    }

    public static string DescribeForPrompt()
    {
        var sb = new StringBuilder();
        _ = sb.AppendLine("Components:");
        foreach (var c in ComponentsMap.Values.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            _ = sb.Append("  - ").Append(c.Name).Append(": ").Append(c.Description)
              .Append(" Props: [").Append(string.Join(", ", c.AllowedProps)).AppendLine("]");
        }
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Layout types: {string.Join(", ", LayoutTypes.Order(StringComparer.Ordinal))}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Events: {string.Join(", ", Events.Order(StringComparer.Ordinal))}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"RunOn targets: {string.Join(", ", RunOnTargets.Order(StringComparer.Ordinal))}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Rule actions: {string.Join(", ", ActionTypes.Order(StringComparer.Ordinal))}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Theme sources: {string.Join(", ", ThemeSources.Order(StringComparer.Ordinal))}; densities: {string.Join(", ", ThemeDensities.Order(StringComparer.Ordinal))}");
        _ = sb.AppendLine("Context menus: contextMenus.threadRow is a list of { id, label, altLabel?, action, params?, shortcut?, danger?, separatorBefore?, macroSteps? }.");
        _ = sb.AppendLine("  Actions: toggle_star, toggle_read, star, unstar, mark_read, mark_unread, archive, prompt_label, label:<name>, snooze (params.hours), scam_check, open_dossier, trash, purge.");
        _ = sb.AppendLine("Mailien query syntax: in:inbox, in:sent, in:archive, in:trash, label:Name, label:\"Multi Word\", unread:true, starred:true, from:addr, subject:text, has:attachment, has:unsubscribe, has:userlabels, -has:userlabels, sender.in_contacts:true, scam.score:>=25.");
        _ = sb.AppendLine("KanbanBoard / TweetDeck swimlane patterns:");
        _ = sb.AppendLine("  - Dynamic per-label swimlanes (TweetDeck-style): component: KanbanBoard with props: { title: \"Label Deck\", source: labels, includeInbox: true, includeUnlabeled: false, columnWidth: 300, showChips: true } (optional includeLabels: [...], excludeLabels: [...], maxColumns: 8, showUnreadOnly: false).");
        _ = sb.AppendLine("  - Explicit query swimlanes: component: KanbanBoard with props: { title: \"Triage Deck\", columns: [ { title: \"Inbox\", query: \"in:inbox\" }, { title: \"Outages\", query: \"label:Outages\" } ], columnWidth: 300 }.");
        _ = sb.AppendLine("  - Pair KanbanBoard (ratio: 3) next to ThreadReader (ratio: 2) inside a horizontal split so clicking any card opens the email.");
        return sb.ToString();
    }
}
