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

    [Fact]
    public void ThreadList_MultiSelectCheckboxesAndBulkActions_WorkInToolbarAndContextMenu()
    {
        _ = Services.AddMailienUiServices();
        var state = Services.GetRequiredService<WorkspaceStateService>();
        var data = Services.GetRequiredService<IMailienUiDataAdapter>();
        var cut = Render<MalleableShell>();

        cut.WaitForAssertion(() => Assert.True(cut.FindAll(".mln-thread-row").Count >= 3));
        var rows = cut.FindAll(".mln-thread-row");
        string id0 = rows[0].GetAttribute("data-thread-id")!;
        string id1 = rows[1].GetAttribute("data-thread-id")!;
        string id2 = rows[2].GetAttribute("data-thread-id")!;

        // Check first two rows via checkboxes -> bulk toolbar appears with "2 selected".
        cut.Find($"[data-thread-check='{id0}'] input[type='checkbox']").Click();
        cut.Find($"[data-thread-check='{id1}'] input[type='checkbox']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(2, state.SelectedThreadIds.Count);
            Assert.Contains("2 selected", cut.Find(".mln-selection-count").TextContent, StringComparison.Ordinal);
            Assert.NotNull(cut.Find("[data-bulk-bar='true']"));
        });

        // Bulk Star/Unstar via toolbar toggles both checked rows uniformly.
        var starBtn = cut.FindAll("[data-bulk-bar='true'] button")
            .First(b => b.TextContent.Trim() is "Star" or "Unstar");
        bool expectStarred = string.Equals(starBtn.TextContent.Trim(), "Star", StringComparison.Ordinal);
        starBtn.Click();

        cut.WaitForAssertion(async () =>
        {
            var inbox = (await data.QueryThreadsAsync("in:inbox")).ToDictionary(static t => t.Id, StringComparer.Ordinal);
            Assert.Equal(expectStarred, inbox[id0].IsStarred);
            Assert.Equal(expectStarred, inbox[id1].IsStarred);
        });

        // Right-clicking an unchecked row (id2) while id0/id1 are checked only labels/acts on id2.
        cut.Find($".mln-thread-row[data-thread-id='{id2}']")
            .TriggerEvent("oncontextmenu", new MouseEventArgs { Button = 2, ClientX = 100, ClientY = 100 });
        Assert.DoesNotContain("threads selected", cut.Find(".mln-context-header").TextContent, StringComparison.Ordinal);
        cut.Find("[data-menu-item-id='archive']").Click();

        cut.WaitForAssertion(async () =>
        {
            var inbox = await data.QueryThreadsAsync("in:inbox");
            Assert.DoesNotContain(inbox, t => t.Id == id2);
            Assert.Contains(inbox, t => t.Id == id0);
            Assert.Contains(inbox, t => t.Id == id1);
        });

        // Right-clicking a checked row (id0) opens bulk context menu for both checked rows and archives both.
        cut.Find($".mln-thread-row[data-thread-id='{id0}']")
            .TriggerEvent("oncontextmenu", new MouseEventArgs { Button = 2, ClientX = 100, ClientY = 100 });
        Assert.Contains("2 threads selected", cut.Find(".mln-context-header").TextContent, StringComparison.Ordinal);
        Assert.Contains("Archive (2)", cut.Find("[data-menu-item-id='archive']").TextContent, StringComparison.Ordinal);
        cut.Find("[data-menu-item-id='archive']").Click();

        cut.WaitForAssertion(async () =>
        {
            var inbox = await data.QueryThreadsAsync("in:inbox");
            Assert.DoesNotContain(inbox, t => t.Id == id0);
            Assert.DoesNotContain(inbox, t => t.Id == id1);
            Assert.False(state.HasMultiSelection);
        });
    }
}
