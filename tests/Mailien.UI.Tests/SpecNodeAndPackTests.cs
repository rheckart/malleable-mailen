using Bunit;
using Mailien.Specs;
using Mailien.UI.Components;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class SpecNodeAndPackTests : BunitContext
{
    public SpecNodeAndPackTests()
    {
        Services.AddMailienUiServices();
    }

    [Fact]
    public void UiComponentRegistry_MapsAll13SpecComponents()
    {
        Assert.Equal(13, ComponentRegistry.Components.Count);
        foreach (var name in ComponentRegistry.Components.Keys)
        {
            Assert.True(UiComponentRegistry.TryResolve(name, out var type), $"Missing UI mapping for '{name}'.");
            Assert.NotNull(type);
        }
    }

    [Theory]
    [InlineData("classic-omamail", "desktop")]
    [InlineData("classic-omamail", "mobile")]
    [InlineData("dev-triage", "desktop")]
    [InlineData("dev-triage", "mobile")]
    [InlineData("finance-receipts", "desktop")]
    [InlineData("finance-receipts", "mobile")]
    [InlineData("hey-screener", "desktop")]
    [InlineData("hey-screener", "mobile")]
    public void MalleableShell_RendersAllStarterPacks_AtDesktopAndMobileBreakpoints(string slug, string breakpoint)
    {
        var state = Services.GetRequiredService<WorkspaceStateService>();
        Assert.True(state.SwitchStarterPack(slug));
        state.SetBreakpoint(breakpoint);

        var cut = Render<MalleableShell>();

        Assert.DoesNotContain("Unknown component", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(cut.FindAll("[data-component]"));

        if (breakpoint == "mobile")
        {
            Assert.NotEmpty(cut.FindAll(".mln-mobile-nav"));
        }
        else
        {
            Assert.Empty(cut.FindAll(".mln-mobile-nav"));
        }

        // Render every perspective in the pack through SpecNode.
        foreach (var perspective in state.ActiveSpec.Perspectives)
        {
            var layout = breakpoint == "mobile" && perspective.MobileLayout is not null
                ? perspective.MobileLayout
                : perspective.Layout;
            var nodeCut = Render<SpecNode>(p => p.Add(x => x.Node, layout));
            Assert.DoesNotContain("Unknown component", nodeCut.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.NotEmpty(nodeCut.FindAll("[data-component]"));
        }
    }

    [Fact]
    public void SpecNode_SupportsAllLayoutTypes_AndBreakpointFiltering()
    {
        var state = Services.GetRequiredService<WorkspaceStateService>();
        state.SetBreakpoint("desktop");

        var root = new LayoutNode
        {
            Type = "tabs",
            Children =
            [
                new LayoutNode
                {
                    Type = "grid",
                    Props = new() { ["title"] = "GridTab", ["columns"] = 2 },
                    Children =
                    [
                        new LayoutNode { Component = "ScopeTree", Breakpoint = "desktop" },
                        new LayoutNode { Component = "CardRail", Breakpoint = "mobile" }
                    ]
                },
                new LayoutNode
                {
                    Type = "drawer",
                    Props = new() { ["title"] = "OpsDrawer", ["defaultOpen"] = false },
                    Children =
                    [
                        new LayoutNode { Component = "ScamFeed" }
                    ]
                }
            ]
        };

        var cut = Render<SpecNode>(p => p.Add(x => x.Node, root));

        // Desktop: ScopeTree visible, CardRail filtered out.
        Assert.Single(cut.FindAll("[data-component='ScopeTree']"));
        Assert.Empty(cut.FindAll("[data-component='CardRail']"));

        // Switch breakpoint to mobile: CardRail visible, ScopeTree filtered out.
        state.SetBreakpoint("mobile");
        cut = Render<SpecNode>(p => p.Add(x => x.Node, root));
        Assert.Empty(cut.FindAll("[data-component='ScopeTree']"));
        Assert.Single(cut.FindAll("[data-component='CardRail']"));

        // Switch tab to drawer and expand it.
        cut.FindAll(".mln-tab-btn")[1].Click();
        Assert.Empty(cut.FindAll("[data-component='ScamFeed']"));
        cut.Find(".mln-drawer-toggle").Click();
        Assert.Single(cut.FindAll("[data-component='ScamFeed']"));
    }
}
