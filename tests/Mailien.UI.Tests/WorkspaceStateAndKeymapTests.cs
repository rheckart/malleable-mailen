using Mailien.Specs;
using Mailien.UI.Services;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class WorkspaceStateAndKeymapTests
{
    [Fact]
    public void WorkspaceStateService_TimeMachineUndoRedo_IsImmutable()
    {
        var state = new WorkspaceStateService();
        Assert.False(state.CanUndo);
        Assert.False(state.CanRedo);
        string originalName = state.ActiveSpec.Metadata.Name;
        string originalYaml = state.ActiveSpecYaml;

        var edited = WorkspaceSpecCodec.DeserializeYaml(originalYaml);
        edited.Metadata.Name = "Custom v2";
        Assert.True(state.ApplySpec(edited, "Renamed to Custom v2").IsValid);
        Assert.Equal("Custom v2", state.ActiveSpec.Metadata.Name);
        Assert.True(state.CanUndo);
        Assert.False(state.CanRedo);

        // Mutating the caller's object must not corrupt stored history.
        edited.Metadata.Name = "Mutated outside";
        Assert.Equal("Custom v2", state.ActiveSpec.Metadata.Name);

        // Invalid spec fails without altering active state or history.
        int historyCountBefore = state.History.Count;
        var bad = new WorkspaceSpec { SpecVersion = 99 };
        Assert.False(state.ApplySpec(bad, "Invalid").IsValid);
        Assert.Equal(historyCountBefore, state.History.Count);
        Assert.Equal("Custom v2", state.ActiveSpec.Metadata.Name);

        // Undo -> Redo round-trip.
        Assert.True(state.Undo());
        Assert.Equal(originalName, state.ActiveSpec.Metadata.Name);
        Assert.True(state.CanRedo);

        Assert.True(state.Redo());
        Assert.Equal("Custom v2", state.ActiveSpec.Metadata.Name);

        // Branching after Undo truncates redo tail.
        Assert.True(state.Undo());
        var branched = WorkspaceSpecCodec.DeserializeYaml(originalYaml);
        branched.Metadata.Name = "Branch v3";
        Assert.True(state.ApplySpec(branched, "Branched").IsValid);
        Assert.False(state.CanRedo);
        Assert.Equal(2, state.History.Count);
    }

    [Fact]
    public void WorkspaceStateService_ForkLens_AddsCopyAndSupportsUndo()
    {
        var state = new WorkspaceStateService();
        int initialLensCount = state.ActiveSpec.Lenses.Count;
        var baseLens = state.ActiveSpec.Lenses[0];

        var res = state.ForkLens(baseLens, "Custom OTP Fork");
        Assert.True(res.IsValid);
        Assert.Equal(initialLensCount + 1, state.ActiveSpec.Lenses.Count);
        Assert.Contains(state.ActiveSpec.Lenses, l => l.Name == "Custom OTP Fork");

        Assert.True(state.Undo());
        Assert.Equal(initialLensCount, state.ActiveSpec.Lenses.Count);
    }

    [Fact]
    public async Task KeymapService_DispatchesNavigationActionsShortcutsAndChords()
    {
        var data = new InMemoryUiDataAdapter();
        var state = new WorkspaceStateService();
        var keymaps = new KeymapService(state, data);

        // Add a custom chord binding "g i" -> search:label:Outages.
        var spec = WorkspaceSpecCodec.DeserializeYaml(state.ActiveSpecYaml);
        spec.Keymaps.Add(new KeymapSpec
        {
            Keys = "g i",
            Description = "Jump to Outages",
            Actions = ["search:label:Outages"]
        });
        Assert.True(state.ApplySpec(spec, "Add g i chord").IsValid);

        // j / k navigation
        Assert.True(await keymaps.TryDispatchKeyAsync("j", "mail"));
        string? first = state.SelectedThreadId;
        Assert.NotNull(first);

        Assert.True(await keymaps.TryDispatchKeyAsync("j", "mail"));
        string? second = state.SelectedThreadId;
        Assert.NotNull(second);
        Assert.NotEqual(first, second);

        Assert.True(await keymaps.TryDispatchKeyAsync("k", "mail"));
        Assert.Equal(first, state.SelectedThreadId);

        // s toggles star on selected thread
        Assert.True(await keymaps.TryDispatchKeyAsync("s", "mail"));

        // Ctrl+2 switches to second perspective (Calendar)
        Assert.True(await keymaps.TryDispatchKeyAsync("Ctrl+2"));
        Assert.Equal("calendar", state.ActivePerspectiveId);

        // Ctrl+K toggles Sculptor drawer
        Assert.False(state.IsSculptorOpen);
        Assert.True(await keymaps.TryDispatchKeyAsync("Ctrl+K"));
        Assert.True(state.IsSculptorOpen);

        // Multi-key chord g i
        Assert.True(await keymaps.TryDispatchKeyAsync("g"));
        Assert.Equal("g", keymaps.PendingChordPrefix);
        Assert.True(await keymaps.TryDispatchKeyAsync("i"));
        Assert.Null(keymaps.PendingChordPrefix);
        Assert.Equal("label:Outages", state.SearchQuery);

        // Ctrl+Z undoes spec edit
        Assert.True(await keymaps.TryDispatchKeyAsync("Ctrl+Z"));
        Assert.DoesNotContain(state.ActiveSpec.Keymaps, k => k.Keys == "g i");

        // Ctrl+Shift+Z redoes spec edit
        Assert.True(await keymaps.TryDispatchKeyAsync("Ctrl+Shift+Z"));
        Assert.Contains(state.ActiveSpec.Keymaps, k => k.Keys == "g i");
    }

    [Fact]
    public async Task KeymapService_VisibleThreadIds_DriveSyncNavigationAndFallbackRespectsPerspective()
    {
        var data = new InMemoryUiDataAdapter();
        var state = new WorkspaceStateService();
        var keymaps = new KeymapService(state, data);

        // Registered visible list order wins synchronously over default in:inbox query order.
        state.SetVisibleThreadIds("list-a", ["custom-1", "custom-2", "custom-3"]);
        state.SelectThread("custom-1");

        var nextTask = keymaps.TryDispatchKeyAsync("j", "mail");
        Assert.True(nextTask.IsCompletedSuccessfully);
        Assert.True(await nextTask);
        Assert.Equal("custom-2", state.SelectedThreadId);

        var nextTask2 = keymaps.TryDispatchKeyAsync("j", "mail");
        Assert.True(nextTask2.IsCompletedSuccessfully);
        Assert.True(await nextTask2);
        Assert.Equal("custom-3", state.SelectedThreadId);

        var prevTask = keymaps.TryDispatchKeyAsync("k", "mail");
        Assert.True(prevTask.IsCompletedSuccessfully);
        Assert.True(await prevTask);
        Assert.Equal("custom-2", state.SelectedThreadId);

        // Clearing visible IDs drops back to empty when nothing else is registered.
        state.ClearVisibleThreadIds("list-a");
        Assert.Empty(state.GetNavigableThreadIds());

        // Fallback j/k works when spec omits explicit keymaps on a list perspective,
        // and returns false on non-list perspectives (calendar / contacts).
        var spec = WorkspaceSpecCodec.DeserializeYaml(state.ActiveSpecYaml);
        _ = spec.Keymaps.RemoveAll(k => k.Keys is "j" or "k");
        Assert.True(state.ApplySpec(spec, "Remove explicit j/k bindings").IsValid);

        state.SetPerspective("mail");
        Assert.True(await keymaps.TryDispatchKeyAsync("j"));

        state.SetPerspective("calendar");
        Assert.False(await keymaps.TryDispatchKeyAsync("j"));
        Assert.False(await keymaps.TryDispatchKeyAsync("k"));

        state.SetPerspective("contacts");
        Assert.False(await keymaps.TryDispatchKeyAsync("j"));
        Assert.False(await keymaps.TryDispatchKeyAsync("k"));
    }

    [Fact]
    public async Task MultiSelect_RangeShortcutsAndBulkActions_WorkUniformly()
    {
        var data = new InMemoryUiDataAdapter();
        var state = new WorkspaceStateService();
        var keymaps = new KeymapService(state, data);

        var inbox = await data.QueryThreadsAsync("in:inbox");
        Assert.True(inbox.Count >= 3);
        List<string> orderedIds = [.. inbox.Select(static t => t.Id)];
        state.SetVisibleThreadIds("inbox-list", orderedIds);
        state.SelectThread(orderedIds[0]);

        // Shift-range selects contiguous rows [0..2].
        state.SelectThreadRange(orderedIds[2], orderedIds);
        Assert.Equal(3, state.SelectedThreadIds.Count);
        Assert.True(state.IsThreadChecked(orderedIds[0]));
        Assert.True(state.IsThreadChecked(orderedIds[1]));
        Assert.True(state.IsThreadChecked(orderedIds[2]));

        // Right-clicking a checked row targets all checked rows; clicking an unchecked row targets only that row.
        Assert.Equal(3, state.GetActionTargetThreadIds(orderedIds[1]).Count);
        if (orderedIds.Count > 3)
            Assert.Equal([orderedIds[3]], state.GetActionTargetThreadIds(orderedIds[3]));

        // Make selection mixed read/unread, then bulk toggle_read ('u') makes all selected threads read uniformly.
        await data.ApplyThreadActionAsync(orderedIds[0], "mark_read");
        await data.ApplyThreadActionAsync(orderedIds[1], "mark_unread");
        await data.ApplyThreadActionAsync(orderedIds[2], "mark_read");
        Assert.True(await keymaps.TryDispatchKeyAsync("u", "mail"));
        var afterRead = (await data.QueryThreadsAsync("in:inbox")).ToDictionary(static t => t.Id, StringComparer.Ordinal);
        Assert.Equal(0, afterRead[orderedIds[0]].UnreadCount);
        Assert.Equal(0, afterRead[orderedIds[1]].UnreadCount);
        Assert.Equal(0, afterRead[orderedIds[2]].UnreadCount);

        // Bulk label via ExecuteActionsAsync labels all 3 threads.
        Assert.True(await keymaps.ExecuteActionsAsync(["label:BulkTagged"]));
        var afterLabel = (await data.QueryThreadsAsync("in:inbox")).ToDictionary(static t => t.Id, StringComparer.Ordinal);
        Assert.Contains("BulkTagged", afterLabel[orderedIds[0]].Labels, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("BulkTagged", afterLabel[orderedIds[1]].Labels, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("BulkTagged", afterLabel[orderedIds[2]].Labels, StringComparer.OrdinalIgnoreCase);

        // Bulk archive via 'e' archives all 3 selected threads and clears their checked state.
        Assert.True(await keymaps.TryDispatchKeyAsync("e", "mail"));
        Assert.False(state.HasMultiSelection);
        var remainingInbox = await data.QueryThreadsAsync("in:inbox");
        Assert.DoesNotContain(remainingInbox, t => t.Id == orderedIds[0]);
        Assert.DoesNotContain(remainingInbox, t => t.Id == orderedIds[1]);
        Assert.DoesNotContain(remainingInbox, t => t.Id == orderedIds[2]);

        // x toggles current row and Ctrl+A selects all remaining visible rows; changing search clears selection.
        List<string> remainingIds = [.. remainingInbox.Select(static t => t.Id)];
        state.SetVisibleThreadIds("inbox-list", remainingIds);
        state.SelectThread(remainingIds[0]);
        Assert.True(await keymaps.TryDispatchKeyAsync("x", "mail"));
        Assert.True(state.IsThreadChecked(remainingIds[0]));
        Assert.True(await keymaps.TryDispatchKeyAsync("Ctrl+A", "mail"));
        Assert.Equal(remainingIds.Count, state.SelectedThreadIds.Count);

        state.SetSearchQuery("in:archive");
        Assert.False(state.HasMultiSelection);
    }
}
