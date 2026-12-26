using Bunit;
using Mailien.Specs;
using Mailien.UI.Components;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class SpecNodeAndPackTests : BunitContext
{
    public SpecNodeAndPackTests() => _ = Services.AddMailienUiServices();

    [Fact]
    public void UiComponentRegistry_MapsAll13SpecComponents()
    {
        Assert.Equal(13, ComponentRegistry.Components.Count);
        foreach (string name in ComponentRegistry.Components.Keys)
        {
            Assert.True(UiComponentRegistry.TryResolve(name, out var type), $"Missing UI mapping for '{name}'.");
            Assert.NotNull(type);
        }
    }

    [Theory]
    [InlineData("classic-omamail", "desktop")]
    [InlineData("classic-omamail", "mobile")]
    [InlineData("auto-label-inbox", "desktop")]
    [InlineData("auto-label-inbox", "mobile")]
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
        _ = Assert.Single(cut.FindAll("[data-component='ScopeTree']"));
        Assert.Empty(cut.FindAll("[data-component='CardRail']"));

        // Switch breakpoint to mobile: CardRail visible, ScopeTree filtered out.
        state.SetBreakpoint("mobile");
        cut = Render<SpecNode>(p => p.Add(x => x.Node, root));
        Assert.Empty(cut.FindAll("[data-component='ScopeTree']"));
        _ = Assert.Single(cut.FindAll("[data-component='CardRail']"));

        // Switch tab to drawer and expand it.
        cut.FindAll(".mln-tab-btn")[1].Click();
        Assert.Empty(cut.FindAll("[data-component='ScamFeed']"));
        cut.Find(".mln-drawer-toggle").Click();
        _ = Assert.Single(cut.FindAll("[data-component='ScamFeed']"));
    }

    [Fact]
    public void CustomPacks_SavePersistReloadOverlayAndDelete_RoundTripCorrectly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mailien-custom-packs-{Guid.NewGuid():N}");
        try
        {
            var catalog1 = new StarterPackCatalog(tempDir);
            var state = new WorkspaceStateService(catalog1);

            // Enable auto-label-inbox as an overlay rules pack, then sculpt a TweetDeck perspective.
            Assert.True(state.SetOverlayPackEnabled("auto-label-inbox", true));
            var spec = WorkspaceSpecCodec.DeserializeYaml(state.ActiveSpecYaml);
            spec.Perspectives.Add(new PerspectiveSpec
            {
                Id = "tweetdeck",
                Title = "TweetDeck",
                Layout = new LayoutNode
                {
                    Component = "KanbanBoard",
                    Props = new(StringComparer.Ordinal) { ["source"] = "labels", ["includeInbox"] = true }
                }
            });
            Assert.True(state.ApplySpec(spec, "Added TweetDeck view", source: "ai-sculptor").IsValid);

            // Built-in slug collision is rejected.
            var (ok, _, _) = state.SaveCurrentWorkspaceAsPack("Classic Copy", slug: "classic-omamail");
            Assert.False(ok);

            // Save with overlay rules included -> bakes auto-classify-inbox into the custom pack!
            var (savedOk, savedError, savedPack) = state.SaveCurrentWorkspaceAsPack(
                name: "TweetDeck Labels",
                slug: null,
                description: "Label swimlanes with auto-labeling rules.",
                tags: ["tweetdeck", "labels"],
                includeOverlayRules: true,
                activateAfterSave: true);
            Assert.True(savedOk, savedError);
            Assert.NotNull(savedPack);
            Assert.Equal("tweetdeck-labels", savedPack!.Slug);
            Assert.True(savedPack.IsCustom);
            Assert.True(File.Exists(Path.Combine(tempDir, "tweetdeck-labels.mailien.yaml")));
            Assert.Equal("tweetdeck-labels", state.BaseSpec.Metadata.Slug);

            var savedSpec = WorkspaceSpecCodec.DeserializeYaml(savedPack.SpecYaml);
            Assert.Contains(savedSpec.Perspectives, p => p.Id == "tweetdeck");
            Assert.Contains(savedSpec.Rules, r => r.Id == "auto-classify-inbox");

            // Save ONLY the TweetDeck view without rules/lenses -> clean 1-view layout pack.
            var (viewOnlyOk, viewOnlyError, viewOnlyPack) = state.SaveCurrentWorkspaceAsPack(
                name: "TweetDeck Only",
                slug: "tweetdeck-only",
                description: "Pure TweetDeck layout.",
                includeOverlayRules: false,
                activateAfterSave: false,
                onlyPerspectiveId: "tweetdeck",
                includeRulesAndLenses: false);
            Assert.True(viewOnlyOk, viewOnlyError);
            var viewOnlySpec = WorkspaceSpecCodec.DeserializeYaml(viewOnlyPack!.SpecYaml);
            _ = Assert.Single(viewOnlySpec.Perspectives);
            Assert.Equal("tweetdeck", viewOnlySpec.Perspectives[0].Id);
            Assert.Equal("Ctrl+1", viewOnlySpec.Perspectives[0].Shortcut);
            Assert.Empty(viewOnlySpec.Rules);
            Assert.Empty(viewOnlySpec.Lenses);

            // Reload a fresh catalog from disk and verify the custom pack is discovered and usable as layout or overlay.
            var catalog2 = new StarterPackCatalog(tempDir);
            Assert.True(catalog2.TryGet("tweetdeck-labels", out var reloaded));
            Assert.NotNull(reloaded);
            Assert.True(reloaded!.IsCustom);
            Assert.Equal("TweetDeck Labels", reloaded.Name);

            var state2 = new WorkspaceStateService(catalog2);
            Assert.True(state2.SwitchStarterPack("tweetdeck-labels"));
            Assert.Contains(state2.ActiveSpec.Perspectives, p => p.Id == "tweetdeck");
            Assert.True(state2.SwitchStarterPack("classic-omamail"));
            Assert.True(state2.SetOverlayPackEnabled("tweetdeck-labels", true));
            Assert.Contains(state2.ActiveSpec.Rules, r => r.Id == "auto-classify-inbox");

            // Delete removes from catalog, disables active overlay, and deletes disk file.
            Assert.True(state2.DeleteCustomPack("tweetdeck-labels"));
            Assert.False(catalog2.TryGet("tweetdeck-labels", out _));
            Assert.False(state2.IsOverlayPackEnabled("tweetdeck-labels"));
            Assert.False(File.Exists(Path.Combine(tempDir, "tweetdeck-labels.mailien.yaml")));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
