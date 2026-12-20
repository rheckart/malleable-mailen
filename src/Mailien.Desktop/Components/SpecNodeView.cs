using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.Specs;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed class SpecNodeView : Component
{
    private string _activeTab = "0";

    public LayoutNode? Node { get; set; }

    protected override bool PropsEqual(Component other) =>
        other is SpecNodeView o && ReferenceEquals(Node, o.Node);

    protected override void AdoptProps(Component other)
    {
        if (other is SpecNodeView o && !ReferenceEquals(Node, o.Node))
        {
            Node = o.Node;
            _activeTab = "0";
        }
    }

    protected override Node Build()
    {
        var node = Node;
        if (node is null)
            return UiHelpers.Box();

        if (node.Children.Count > 0)
        {
            return (node.Type ?? "split").ToLowerInvariant() switch
            {
                "grid" => BuildContainer("mln-aw-grid", node.Children),
                "stack" => BuildContainer("mln-aw-split-v", node.Children),
                "tabs" => BuildTabs(node.Children),
                _ => BuildContainer(string.Equals(node.Direction, "vertical", StringComparison.OrdinalIgnoreCase) ? "mln-aw-split-v" : "mln-aw-split-h", node.Children)
            };
        }

        return RenderWidget(node.Component, node.Props);
    }

    private Node BuildContainer(string className, IReadOnlyList<LayoutNode> children)
    {
        var items = new List<Node>(children.Count);
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var ratio = child.Ratio is { } r && r > 0 ? r : 1.0;
            var slot = new Div
            {
                Key = $"{i}:{child.Component ?? child.Type}:{child.Props.Count}",
                Class = "mln-aw-node-slot",
                Style = $"flex: {ratio.ToString("0.##", CultureInfo.InvariantCulture)} 1 0; min-width: {(child.MinWidth > 0 ? child.MinWidth : 120)}px;",
                Children = [new SpecNodeView { Key = $"{i}:{child.Component ?? child.Type}:{child.Props.Count}", Node = child }]
            };
            items.Add(slot);
        }
        return UiHelpers.Box(className, items);
    }

    private Node BuildTabs(IReadOnlyList<LayoutNode> children)
    {
        var triggers = new List<Node>(children.Count);
        var contents = new List<Node>(children.Count);
        for (int i = 0; i < children.Count; i++)
        {
            var key = i.ToString(CultureInfo.InvariantCulture);
            var child = children[i];
            var title = child.Component ?? $"Tab {i + 1}";
            triggers.Add(new TabsTrigger { Value = key, Children = [new UIText(title)] });
            contents.Add(new TabsContent { Value = key, Children = [new SpecNodeView { Node = child }] });
        }

        return new Tabs
        {
            Value = _activeTab,
            ValueChanged = v => { if (!string.IsNullOrEmpty(v)) { _activeTab = v; Invalidate(); } },
            Class = "flex flex-col flex-1 min-h-0",
            Children =
            [
                new TabsList { Children = new NodeList(triggers) },
                new Fragment(new NodeList(contents))
            ]
        };
    }

    private static Node RenderWidget(string? componentName, Dictionary<string, object?> props)
    {
        IReadOnlyDictionary<string, object?> p = props;
        return componentName switch
        {
            "ScopeTree" => new ScopeTreeView { Props = p },
            "QueryThreadList" => new QueryThreadListView { Props = p },
            "ThreadReader" => new ThreadReaderView { Props = p },
            "CalendarPane" => new CalendarPaneView { Props = p },
            "ContactsPane" => new ContactsPaneView { Props = p },
            "CorrespondentDossier" => new CorrespondentDossierView { Props = p },
            "KanbanBoard" => new KanbanBoardView { Props = p },
            "AnnotationTable" => new AnnotationTableView { Props = p },
            "DigestPanel" => new DigestPanelView { Props = p },
            "CardRail" => new CardRailView { Props = p },
            "ComposePane" => new ComposePaneView { Props = p },
            "ScamFeed" => new ScamFeedView { Props = p },
            "AiSculptorDrawer" => new AiSculptorPanel(),
            _ => UiHelpers.Box("mln-aw-empty", new UIText($"Unknown component: {componentName}"))
        };
    }
}
