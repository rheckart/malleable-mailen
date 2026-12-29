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
}
