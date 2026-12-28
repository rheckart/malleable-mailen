using YamlDotNet.Serialization;

namespace Mailien.Specs;

[YamlSerializable]
public sealed class ContextMenuItemSpec
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? AltLabel { get; set; }
    public string Action { get; set; } = string.Empty;
    public Dictionary<string, object?> Params { get; set; } = [with(StringComparer.Ordinal)];
    public string? Shortcut { get; set; }
    public bool Danger { get; set; }
    public bool SeparatorBefore { get; set; }
    public List<string> MacroSteps { get; set; } = [];
}

public static class ContextMenuDefaults
{
    public const string ThreadRowMenuKey = "threadRow";

    public static List<ContextMenuItemSpec> ThreadRow() =>
    [
        new ContextMenuItemSpec
        {
            Id = "star",
            Label = "Star",
            AltLabel = "Unstar",
            Action = "toggle_star",
            Shortcut = "s"
        },
        new ContextMenuItemSpec
        {
            Id = "read",
            Label = "Mark as read",
            AltLabel = "Mark as unread",
            Action = "toggle_read",
            Shortcut = "u"
        },
        new ContextMenuItemSpec
        {
            Id = "archive",
            Label = "Archive",
            Action = "archive",
            Shortcut = "e",
            SeparatorBefore = true
        },
        new ContextMenuItemSpec
        {
            Id = "label",
            Label = "Add label\u2026",
            Action = "prompt_label",
            Shortcut = "l"
        },
        new ContextMenuItemSpec
        {
            Id = "snooze",
            Label = "Snooze until tomorrow",
            Action = "snooze",
            Params = new(StringComparer.Ordinal) { ["hours"] = 16 }
        },
        new ContextMenuItemSpec
        {
            Id = "scam-check",
            Label = "Run Scam Check",
            Action = "scam_check",
            SeparatorBefore = true
        },
        new ContextMenuItemSpec
        {
            Id = "dossier",
            Label = "Inspect Sender",
            Action = "open_dossier"
        },
        new ContextMenuItemSpec
        {
            Id = "trash",
            Label = "Move to Trash",
            Action = "trash",
            Shortcut = "#",
            SeparatorBefore = true
        },
        new ContextMenuItemSpec
        {
            Id = "purge",
            Label = "Delete Forever",
            Action = "purge",
            Shortcut = "Shift+Del",
            Danger = true
        }
    ];
}
