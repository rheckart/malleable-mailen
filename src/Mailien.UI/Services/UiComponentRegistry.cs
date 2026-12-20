using Mailien.UI.Components.Widgets;

namespace Mailien.UI.Services;

public static class UiComponentRegistry
{
    private static readonly Dictionary<string, Type> ComponentMap =
        new(StringComparer.Ordinal)
        {
            ["ScopeTree"] = typeof(ScopeTreeWidget),
            ["QueryThreadList"] = typeof(QueryThreadListWidget),
            ["ThreadReader"] = typeof(ThreadReaderWidget),
            ["CalendarPane"] = typeof(CalendarPaneWidget),
            ["ContactsPane"] = typeof(ContactsPaneWidget),
            ["CorrespondentDossier"] = typeof(CorrespondentDossierWidget),
            ["KanbanBoard"] = typeof(KanbanBoardWidget),
            ["AnnotationTable"] = typeof(AnnotationTableWidget),
            ["DigestPanel"] = typeof(DigestPanelWidget),
            ["CardRail"] = typeof(CardRailWidget),
            ["ComposePane"] = typeof(ComposePaneWidget),
            ["ScamFeed"] = typeof(ScamFeedWidget),
            ["AiSculptorDrawer"] = typeof(AiSculptorDrawerWidget)
        };

    public static IReadOnlyDictionary<string, Type> AllComponents => ComponentMap;

    public static bool TryResolve(string? componentName, out Type? componentType)
    {
        if (string.IsNullOrWhiteSpace(componentName))
        {
            componentType = null;
            return false;
        }
        return ComponentMap.TryGetValue(componentName, out componentType);
    }

    public static Dictionary<string, object?> BuildParameters(IReadOnlyDictionary<string, object?>? props)
    {
        var safeProps = props is null
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            : new Dictionary<string, object?>(props, StringComparer.Ordinal);

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Props"] = safeProps
        };
    }
}
