using System.Globalization;
using System.Text.RegularExpressions;

namespace Mailien.Specs;

public sealed record SpecValidationIssue(string Code, string Path, string Message);

public sealed record SpecValidationResult(
    bool IsValid,
    IReadOnlyList<SpecValidationIssue> Errors,
    IReadOnlyList<SpecValidationIssue> Warnings);

public static partial class WorkspaceSpecValidator
{
    public const int MaxLayoutDepth = 12;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    static readonly HashSet<string> ValidDays =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday",
        "sun", "mon", "tue", "wed", "thu", "fri", "sat"
    ];

    public static SpecValidationResult Validate(WorkspaceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var errors = new List<SpecValidationIssue>();
        var warnings = new List<SpecValidationIssue>();

        if (spec.SpecVersion != 1)
            errors.Add(new("MLNSPEC001", "specVersion", $"Unsupported specVersion '{spec.SpecVersion}'. Expected 1."));

        if (!string.IsNullOrWhiteSpace(spec.Metadata.Slug) && !SlugRegex().IsMatch(spec.Metadata.Slug))
            errors.Add(new("MLNSPEC002", "metadata.slug", $"Invalid slug '{spec.Metadata.Slug}'. Use lowercase alphanumeric characters and hyphens (2-63 chars)."));

        if (!ComponentRegistry.ThemeSources.Contains(spec.Theme.Source))
            errors.Add(new("MLNSPEC003", "theme.source", $"Unknown theme source '{spec.Theme.Source}'."));

        if (!ComponentRegistry.ThemeDensities.Contains(spec.Theme.Density))
            errors.Add(new("MLNSPEC004", "theme.density", $"Unknown theme density '{spec.Theme.Density}'."));

        if (spec.Theme.FontScale is < 0.6 or > 2.5)
            errors.Add(new("MLNSPEC005", "theme.fontScale", $"fontScale '{spec.Theme.FontScale}' must be between 0.6 and 2.5."));

        // Perspectives
        if (spec.Perspectives.Count == 0)
        {
            errors.Add(new("MLNSPEC010", "perspectives", "At least one perspective is required."));
        }
        else
        {
            var seenPerspectiveIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < spec.Perspectives.Count; i++)
            {
                var p = spec.Perspectives[i];
                string basePath = $"perspectives[{i}]";
                if (string.IsNullOrWhiteSpace(p.Id))
                    errors.Add(new("MLNSPEC011", $"{basePath}.id", "Perspective id is required."));
                else if (!seenPerspectiveIds.Add(p.Id))
                    errors.Add(new("MLNSPEC012", $"{basePath}.id", $"Duplicate perspective id '{p.Id}'."));

                if (string.IsNullOrWhiteSpace(p.Title))
                    errors.Add(new("MLNSPEC013", $"{basePath}.title", "Perspective title is required."));

                ValidateLayoutNode(p.Layout, $"{basePath}.layout", 1, errors, warnings);
                if (p.MobileLayout is not null)
                    ValidateLayoutNode(p.MobileLayout, $"{basePath}.mobileLayout", 1, errors, warnings);
            }
        }

        // Rules
        var seenRuleIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < spec.Rules.Count; i++)
        {
            var r = spec.Rules[i];
            string basePath = $"rules[{i}]";
            if (string.IsNullOrWhiteSpace(r.Id))
                errors.Add(new("MLNSPEC020", $"{basePath}.id", "Rule id is required."));
            else if (!seenRuleIds.Add(r.Id))
                errors.Add(new("MLNSPEC021", $"{basePath}.id", $"Duplicate rule id '{r.Id}'."));

            if (string.IsNullOrWhiteSpace(r.Name))
                warnings.Add(new("MLNSPEC022", $"{basePath}.name", $"Rule '{r.Id}' has no display name."));

            if (!ComponentRegistry.Events.Contains(r.On))
                errors.Add(new("MLNSPEC023", $"{basePath}.on", $"Unknown event '{r.On}'."));

            if (!ComponentRegistry.RunOnTargets.Contains(r.RunOn))
                errors.Add(new("MLNSPEC024", $"{basePath}.runOn", $"Unknown runOn target '{r.RunOn}'."));

            if (r.On == "schedule.cron" && string.IsNullOrWhiteSpace(r.Schedule))
                errors.Add(new("MLNSPEC025", $"{basePath}.schedule", "schedule is required when on is 'schedule.cron'."));

            if (r.When is null && string.IsNullOrWhiteSpace(r.Script))
                errors.Add(new("MLNSPEC026", basePath, "Rule must specify at least 'when' or 'script'."));

            if (r.When is not null)
                ValidateCondition(r.When, $"{basePath}.when", 1, errors);

            if (r.Then.Count == 0 && string.IsNullOrWhiteSpace(r.Script))
                errors.Add(new("MLNSPEC027", $"{basePath}.then", "Rule must specify at least one action in 'then' or a 'script'."));

            for (int j = 0; j < r.Then.Count; j++)
            {
                var action = r.Then[j];
                if (!ComponentRegistry.ActionTypes.Contains(action.Type))
                    errors.Add(new("MLNSPEC028", $"{basePath}.then[{j}].type", $"Unknown rule action '{action.Type}'."));
            }
        }

        // Lenses
        var seenLensIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < spec.Lenses.Count; i++)
        {
            var lens = spec.Lenses[i];
            string basePath = $"lenses[{i}]";
            if (string.IsNullOrWhiteSpace(lens.Id))
                errors.Add(new("MLNSPEC030", $"{basePath}.id", "Lens id is required."));
            else if (!seenLensIds.Add(lens.Id))
                errors.Add(new("MLNSPEC031", $"{basePath}.id", $"Duplicate lens id '{lens.Id}'."));

            if (string.IsNullOrWhiteSpace(lens.AnnotationNamespace))
                errors.Add(new("MLNSPEC032", $"{basePath}.annotationNamespace", "Lens annotationNamespace is required."));

            for (int j = 0; j < lens.RegexExtractors.Count; j++)
            {
                var ex = lens.RegexExtractors[j];
                string exPath = $"{basePath}.regexExtractors[{j}]";
                if (string.IsNullOrWhiteSpace(ex.Field))
                    errors.Add(new("MLNSPEC033", $"{exPath}.field", "Extractor field is required."));
                if (!ComponentRegistry.ExtractorSources.Contains(ex.Source))
                    errors.Add(new("MLNSPEC034", $"{exPath}.source", $"Unknown extractor source '{ex.Source}'."));
                if (!ComponentRegistry.ExtractorValueTypes.Contains(ex.ValueType))
                    errors.Add(new("MLNSPEC035", $"{exPath}.valueType", $"Unknown extractor valueType '{ex.ValueType}'."));
                if (ex.Group < 0)
                    errors.Add(new("MLNSPEC036", $"{exPath}.group", "Extractor capture group must be >= 0."));

                if (string.IsNullOrEmpty(ex.Pattern))
                {
                    errors.Add(new("MLNSPEC037", $"{exPath}.pattern", "Extractor regex pattern is required."));
                }
                else
                {
                    try
                    {
                        _ = new Regex(ex.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                    }
                    catch (ArgumentException argEx)
                    {
                        errors.Add(new("MLNSPEC038", $"{exPath}.pattern", $"Invalid regex pattern '{ex.Pattern}': {argEx.Message}"));
                    }
                }
            }

            if (lens.Card is not null)
            {
                for (int j = 0; j < lens.Card.Actions.Count; j++)
                {
                    var cardAction = lens.Card.Actions[j];
                    if (string.IsNullOrWhiteSpace(cardAction.Label))
                        errors.Add(new("MLNSPEC039", $"{basePath}.card.actions[{j}].label", "Card action label is required."));
                    if (string.IsNullOrWhiteSpace(cardAction.Action))
                        errors.Add(new("MLNSPEC040", $"{basePath}.card.actions[{j}].action", "Card action name is required."));
                }
            }
        }

        // Keymaps
        for (int i = 0; i < spec.Keymaps.Count; i++)
        {
            var km = spec.Keymaps[i];
            string basePath = $"keymaps[{i}]";
            if (string.IsNullOrWhiteSpace(km.Keys))
                errors.Add(new("MLNSPEC050", $"{basePath}.keys", "Keymap keys sequence is required."));
            if (km.Actions.Count == 0)
                errors.Add(new("MLNSPEC051", $"{basePath}.actions", "Keymap must include at least one action."));
        }

        // MCP Exports
        var seenMcpIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < spec.McpExports.Count; i++)
        {
            var m = spec.McpExports[i];
            string basePath = $"mcpExports[{i}]";
            if (string.IsNullOrWhiteSpace(m.Id))
                errors.Add(new("MLNSPEC060", $"{basePath}.id", "MCP export id is required."));
            else if (!seenMcpIds.Add(m.Id))
                errors.Add(new("MLNSPEC061", $"{basePath}.id", $"Duplicate MCP export id '{m.Id}'."));

            if (!ComponentRegistry.McpExportKinds.Contains(m.Kind))
                errors.Add(new("MLNSPEC062", $"{basePath}.kind", $"Unknown MCP export kind '{m.Kind}'."));

            if (string.IsNullOrWhiteSpace(m.Name))
                errors.Add(new("MLNSPEC063", $"{basePath}.name", "MCP export name is required."));
        }

        // Context Menus
        foreach (var (menuName, items) in spec.ContextMenus)
        {
            if (string.IsNullOrWhiteSpace(menuName))
            {
                errors.Add(new("MLNSPEC070", "contextMenus", "Context menu name must not be empty."));
                continue;
            }

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                string itemPath = $"contextMenus.{menuName}[{i}]";
                if (string.IsNullOrWhiteSpace(item.Label))
                    errors.Add(new("MLNSPEC071", $"{itemPath}.label", "Context menu item label is required."));
                if (string.IsNullOrWhiteSpace(item.Action) && item.MacroSteps.Count == 0)
                    errors.Add(new("MLNSPEC072", itemPath, "Context menu item must specify 'action' or at least one entry in 'macroSteps'."));
            }
        }

        return new SpecValidationResult(errors.Count == 0, errors, warnings);
    }

    static void ValidateLayoutNode(
        LayoutNode node,
        string path,
        int depth,
        List<SpecValidationIssue> errors,
        List<SpecValidationIssue> warnings)
    {
        if (depth > MaxLayoutDepth)
        {
            errors.Add(new("MLNSPEC014", path, $"Layout nesting exceeds maximum depth of {MaxLayoutDepth}."));
            return;
        }

        if (!ComponentRegistry.Breakpoints.Contains(node.Breakpoint))
            errors.Add(new("MLNSPEC015", $"{path}.breakpoint", $"Unknown breakpoint '{node.Breakpoint}'."));

        if (node.Ratio is { } ratio && (ratio <= 0 || ratio > 10))
            errors.Add(new("MLNSPEC016", $"{path}.ratio", $"Layout ratio '{ratio}' must be > 0 and <= 10."));

        bool hasChildren = node.Children.Count > 0;
        if (hasChildren)
        {
            if (string.IsNullOrWhiteSpace(node.Type) || !ComponentRegistry.LayoutTypes.Contains(node.Type))
                errors.Add(new("MLNSPEC017", $"{path}.type", $"Container layout node must have a valid type (got '{node.Type}')."));

            if (!string.IsNullOrWhiteSpace(node.Direction) && !ComponentRegistry.LayoutDirections.Contains(node.Direction))
                errors.Add(new("MLNSPEC018", $"{path}.direction", $"Unknown layout direction '{node.Direction}'."));

            for (int i = 0; i < node.Children.Count; i++)
                ValidateLayoutNode(node.Children[i], $"{path}.children[{i}]", depth + 1, errors, warnings);
        }
        else
        {
            if (!ComponentRegistry.TryGetComponent(node.Component, out _))
                errors.Add(new("MLNSPEC019", $"{path}.component", $"Unknown component '{node.Component}'."));
        }
    }

    static void ValidateCondition(
        RuleConditionSpec condition,
        string path,
        int depth,
        List<SpecValidationIssue> errors)
    {
        if (depth > 8)
        {
            errors.Add(new("MLNSPEC029", path, "Condition nesting exceeds maximum depth of 8."));
            return;
        }

        if (!string.IsNullOrWhiteSpace(condition.After) && !IsValidTimeOfDay(condition.After))
            errors.Add(new("MLNSPEC029", $"{path}.after", $"Invalid time '{condition.After}'. Expected HH:mm."));

        if (!string.IsNullOrWhiteSpace(condition.Before) && !IsValidTimeOfDay(condition.Before))
            errors.Add(new("MLNSPEC029", $"{path}.before", $"Invalid time '{condition.Before}'. Expected HH:mm."));

        if (condition.DaysOfWeek is not null)
        {
            foreach (string day in condition.DaysOfWeek)
            {
                if (!ValidDays.Contains(day))
                    errors.Add(new("MLNSPEC029", $"{path}.daysOfWeek", $"Invalid day of week '{day}'."));
            }
        }

        if (condition.Not is not null)
            ValidateCondition(condition.Not, $"{path}.not", depth + 1, errors);

        if (condition.All is not null)
        {
            for (int i = 0; i < condition.All.Count; i++)
                ValidateCondition(condition.All[i], $"{path}.all[{i}]", depth + 1, errors);
        }

        if (condition.Any is not null)
        {
            for (int i = 0; i < condition.Any.Count; i++)
                ValidateCondition(condition.Any[i], $"{path}.any[{i}]", depth + 1, errors);
        }
    }

    internal static bool IsValidTimeOfDay(string value) =>
        TimeOnly.TryParseExact(value.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
