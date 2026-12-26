using Bunit;
using Mailien.Specs;
using Mailien.UI.Components;
using Mailien.UI.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class ContextMenuTests : BunitContext
{
    [Fact]
    public void RightClickThreadRow_OpensMenu_AndTogglesStarReadAndArchive()
    {
        _ = Services.AddMailienUiServices();
        var data = Services.GetRequiredService<IMailienUiDataAdapter>();
        var cut = Render<MalleableShell>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mln-thread-row")));
        var firstRow = cut.Find(".mln-thread-row");
        string threadId = firstRow.GetAttribute("data-thread-id")!;

        // Open context menu via right-click
        cut.Find($".mln-thread-row[data-thread-id='{threadId}']")
            .TriggerEvent("oncontextmenu", new MouseEventArgs { Button = 2, ClientX = 120, ClientY = 180 });

        var menu = cut.Find("[role='menu']");
        Assert.Contains("Archive", menu.TextContent, StringComparison.Ordinal);
        Assert.Contains("Delete Forever", menu.TextContent, StringComparison.Ordinal);

        // Star thread
        var starBtn = cut.Find("[data-menu-item-id='star']");
        string initialStarLabel = starBtn.TextContent;
        starBtn.Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[role='menu']")));

        // Re-open menu on same thread and verify AltLabel toggled (Star <-> Unstar)
        cut.Find($".mln-thread-row[data-thread-id='{threadId}']")
            .TriggerEvent("oncontextmenu", new MouseEventArgs { Button = 2, ClientX = 120, ClientY = 180 });
        string toggledStarLabel = cut.Find("[data-menu-item-id='star']").TextContent;
        Assert.NotEqual(initialStarLabel, toggledStarLabel);

        // Toggle read state
        var readBtn = cut.Find("[data-menu-item-id='read']");
        string initialReadLabel = readBtn.TextContent;
        readBtn.Click();

        cut.Find($".mln-thread-row[data-thread-id='{threadId}']")
            .TriggerEvent("oncontextmenu", new MouseEventArgs { Button = 2, ClientX = 120, ClientY = 180 });
        string toggledReadLabel = cut.Find("[data-menu-item-id='read']").TextContent;
        Assert.NotEqual(initialReadLabel, toggledReadLabel);

        // Archive thread and verify it leaves inbox
        cut.Find("[data-menu-item-id='archive']").Click();
        cut.WaitForAssertion(async () =>
        {
            var inbox = await data.QueryThreadsAsync("in:inbox");
            Assert.DoesNotContain(inbox, t => t.Id == threadId);
        });
    }

    [Fact]
    public async Task CustomContextMenuMacro_ExecutesAllStepsOnRightClickedThread()
    {
        _ = Services.AddMailienUiServices();
        var state = Services.GetRequiredService<WorkspaceStateService>();
        var data = Services.GetRequiredService<IMailienUiDataAdapter>();

        var spec = WorkspaceSpecCodec.DeserializeYaml(state.ActiveSpecYaml);
        spec.ContextMenus[ContextMenuDefaults.ThreadRowMenuKey] =
        [
            new ContextMenuItemSpec
            {
                Id = "vip-triage",
                Label = "VIP Triage",
                MacroSteps = ["mark_read", "label:VIP", "archive"]
            }
        ];
        Assert.True(state.ApplySpec(spec, "Add custom context menu macro").IsValid);

        var cut = Render<MalleableShell>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mln-thread-row")));
        string targetId = cut.Find(".mln-thread-row").GetAttribute("data-thread-id")!;

        cut.Find($".mln-thread-row[data-thread-id='{targetId}']")
            .TriggerEvent("oncontextmenu", new MouseEventArgs { Button = 2, ClientX = 90, ClientY = 90 });

        var macroBtn = cut.Find("[data-menu-item-id='vip-triage']");
        Assert.Contains("VIP Triage", macroBtn.TextContent, StringComparison.Ordinal);
        macroBtn.Click();

        var archived = await data.QueryThreadsAsync("in:archive");
        var thread = Assert.Single(archived, t => t.Id == targetId);
        Assert.Equal(0, thread.UnreadCount);
        Assert.Contains(thread.Labels, l => string.Equals(l, "VIP", StringComparison.OrdinalIgnoreCase));
    }
}
