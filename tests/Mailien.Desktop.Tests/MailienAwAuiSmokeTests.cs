using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.Threading;
using AwAUI.UI;
using Mailien.Data;
using Mailien.Desktop;
using Mailien.Desktop.Components;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.Desktop.Tests;

public sealed class MailienAwAuiSmokeTests
{
    private sealed class ImmediateDispatcher : IDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    static MailienAwAuiSmokeTests()
    {
        ShadcnTheme.Register();
    }

    private static (UIRoot Root, MailienAwAuiHost Host) MountShell()
    {
        _ = new HeadlessPlatform();
        var services = new ServiceCollection();
        services.AddMailienUiServices();
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false));

        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(Context.Provide(host, new MailienShell()));
        PumpFrames(root);
        return (root, host);
    }

    private static void PumpFrames(UIRoot root, int count = 6)
    {
        for (int i = 0; i < count; i++)
            root.RunFrame();
    }

    private static IEnumerable<Element> Walk(Element element)
    {
        yield return element;
        foreach (var child in element.Children)
        {
            foreach (var d in Walk(child))
                yield return d;
        }
    }

    private static string CollectText(Element root) => root.TextContent ?? string.Empty;

    private static IEnumerable<Element> WalkAll(UIRoot root)
    {
        foreach (var e in Walk(root.RootElement))
            yield return e;
        if (root.Overlay?.Element is { } overlay && !ReferenceEquals(overlay, root.RootElement))
        {
            foreach (var e in Walk(overlay))
                yield return e;
        }
    }

    private static string CollectAllText(UIRoot root)
    {
        var baseText = CollectText(root.RootElement);
        if (root.Overlay?.Element is { } overlay && !ReferenceEquals(overlay, root.RootElement))
            return baseText + "\n" + CollectText(overlay);
        return baseText;
    }

    private static void ReplaceInputText(UIRoot root, InputElement input, string newText)
    {
        input.Focus();
        input.SelectAll();
        root.Input.DispatchTextInput(newText);
        PumpFrames(root);
    }

    [Fact]
    public async Task MailienShell_MountsInHeadlessAwAui_RendersWorkspaceAndContextMenus()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        var allElements = Walk(root.RootElement).ToList();
        var text = CollectText(root.RootElement);

        Assert.Contains("Mailien", text, StringComparison.Ordinal);
        Assert.Contains("AwAUI", text, StringComparison.Ordinal);
        Assert.Contains("Classic Omamail", text, StringComparison.Ordinal);
        Assert.Contains("Settings", text, StringComparison.Ordinal);
        Assert.Contains(allElements, e => string.Equals(e.GetAttribute("data-slot"), "context-menu-trigger", StringComparison.Ordinal));

        // Open Settings modal and check all 5 tabs
        host.State.OpenSettings("ai");
        await Task.Delay(100);
        PumpFrames(root);
        var settingsText = CollectAllText(root);
        Assert.Contains("AI Client", settingsText, StringComparison.Ordinal);
        Assert.Contains("Accounts", settingsText, StringComparison.Ordinal);
        Assert.Contains("Cloud & Sync", settingsText, StringComparison.Ordinal);
        Assert.Contains("Scam & MCP", settingsText, StringComparison.Ordinal);
        Assert.Contains("Spec / YAML", settingsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsSpecTab_ShowsActiveYaml_ValidatesLive_AppliesAndRestoresRevision()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        host.State.OpenSettings("spec");
        await Task.Delay(100);
        PumpFrames(root);

        var text = CollectAllText(root);
        Assert.Contains("Spec / YAML", text, StringComparison.Ordinal);
        Assert.Contains("Valid WorkspaceSpec", text, StringComparison.Ordinal);
        Assert.Contains("Persisted Revision History", text, StringComparison.Ordinal);

        var editor = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-yaml-editor", StringComparison.Ordinal));

        Assert.Contains("name: Classic Omamail", editor.Value, StringComparison.Ordinal);

        // 1. Invalid YAML triggers live validation error
        ReplaceInputText(root, editor, "specVersion: 99\nperspectives: []\n");
        var invalidText = CollectAllText(root);
        Assert.Contains("MLNSPEC001", invalidText, StringComparison.Ordinal);
        Assert.Contains("MLNSPEC010", invalidText, StringComparison.Ordinal);

        // 2. Valid edited YAML applies cleanly and updates live workspace
        var editedYaml = host.State.ActiveSpecYaml.Replace("name: Classic Omamail", "name: Custom YAML Workspace", StringComparison.Ordinal);
        Assert.NotEqual(host.State.ActiveSpecYaml, editedYaml);
        ReplaceInputText(root, editor, editedYaml);
        Assert.Contains("Valid WorkspaceSpec", CollectAllText(root), StringComparison.Ordinal);

        var summaryInput = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.Placeholder ?? string.Empty).Contains("Summary", StringComparison.Ordinal));
        ReplaceInputText(root, summaryInput, "Renamed via YAML editor");

        var applyBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Apply YAML", StringComparison.Ordinal));
        root.Input.DispatchClick(applyBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.Equal("Custom YAML Workspace", host.State.ActiveSpec.Metadata.Name);
        Assert.Equal(2, host.State.History.Count);
        Assert.Contains("Custom YAML Workspace", CollectAllText(root), StringComparison.Ordinal);
        Assert.Contains("Renamed via YAML editor", CollectAllText(root), StringComparison.Ordinal);

        // 3. Restore switches back to the earlier revision and syncs editor draft
        var restoreBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Restore", StringComparison.Ordinal)
                        && !e.IsDisabled);
        root.Input.DispatchClick(restoreBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.Equal("Classic Omamail", host.State.ActiveSpec.Metadata.Name);
        var updatedEditor = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-yaml-editor", StringComparison.Ordinal));
        Assert.Contains("name: Classic Omamail", updatedEditor.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspaceSpecEdits_PersistAcrossSimulatedRestart()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mailien-awaui-restart-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store1 = new LocalDbStore(dbPath))
            {
                await store1.InitializeAsync();
                var state1 = new WorkspaceStateService(localStore: store1);
                await state1.LoadPersistedRevisionsAsync();

                var updatedYaml = state1.ActiveSpecYaml.Replace(
                    "name: Classic Omamail",
                    "name: Restart Persistent Workspace",
                    StringComparison.Ordinal);
                var result = state1.ApplySpecYaml(updatedYaml, "Persist across restart", "yaml-editor");
                Assert.True(result.IsValid);
                await state1.FlushPersistenceAsync();
            }

            await using (var store2 = new LocalDbStore(dbPath))
            {
                await store2.InitializeAsync();
                var state2 = new WorkspaceStateService(localStore: store2);
                await state2.LoadPersistedRevisionsAsync();

                Assert.Equal("Restart Persistent Workspace", state2.ActiveSpec.Metadata.Name);
                Assert.Equal(2, state2.History.Count);
                Assert.Equal("Persist across restart", state2.History[state2.HistoryIndex].Summary);
                Assert.Equal("yaml-editor", state2.History[state2.HistoryIndex].Source);
            }
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete($"{dbPath}-wal");
            TryDelete($"{dbPath}-shm");
        }
    }

    [Fact]
    public async Task ThreadRowContextMenu_IncludesCustomizeWithAi_AndOpensSculptorWithPrompt()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        var trigger = WalkAll(root)
            .First(e => string.Equals(e.GetAttribute("data-slot"), "context-menu-trigger", StringComparison.Ordinal));

        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            1,
            new Point(10, 10),
            PointerButtons.Right,
            PointerButtons.Right,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10),
            1f,
            0f,
            0f,
            false);
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            1,
            new Point(10, 10),
            PointerButtons.Right,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20),
            0f,
            0f,
            0f,
            false);
        root.Input.DispatchPointer(in down, trigger);
        root.Input.DispatchPointer(in up, trigger);
        PumpFrames(root);

        var menuItem = WalkAll(root)
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-slot"), "context-menu-item", StringComparison.Ordinal)
                                 && (e.TextContent ?? string.Empty).Contains("Customize context menu with AI…", StringComparison.Ordinal));
        Assert.NotNull(menuItem);

        // Select the context menu item directly and verify Sculptor opens with pre-filled prompt
        root.Input.DispatchClick(menuItem!);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.True(host.State.IsSculptorOpen);
        var drawer = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-drawer", StringComparison.Ordinal));
        var promptArea = Walk(drawer).OfType<InputElement>().First();
        Assert.Contains("contextMenus.threadRow", promptArea.Value, StringComparison.Ordinal);

        // Calling OpenSculptorWithPrompt while already mounted updates via OnChanged()
        host.State.OpenSculptorWithPrompt("Add a VIP badge to starred threads");
        await Task.Delay(50);
        PumpFrames(root);
        drawer = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-drawer", StringComparison.Ordinal));
        promptArea = Walk(drawer).OfType<InputElement>().First();
        Assert.Contains("Add a VIP badge to starred threads", promptArea.Value, StringComparison.Ordinal);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task SwitchingPacksAndPerspectives_TransformsWorkspacePanesBelowTopbar()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        // 1. Classic Omamail perspectives
        var workspace = () => CollectText(Walk(root.RootElement).First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-workspace", StringComparison.Ordinal)));

        var classicMail = workspace();
        Assert.Contains("Scopes", classicMail, StringComparison.Ordinal);
        Assert.Contains("Inbox", classicMail, StringComparison.Ordinal);

        host.State.SetPerspective("calendar");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Calendar", workspace(), StringComparison.Ordinal);
        Assert.DoesNotContain("Scopes", workspace(), StringComparison.Ordinal);

        host.State.SetPerspective("contacts");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Contacts", workspace(), StringComparison.Ordinal);

        // 2. HEY Screener perspectives
        Assert.True(host.State.SwitchStarterPack("hey-screener"));
        await Task.Delay(100);
        PumpFrames(root);
        var heyImbox = workspace();
        Assert.Contains("Imbox", heyImbox, StringComparison.Ordinal);

        host.State.SetPerspective("feed");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("The Feed", workspace(), StringComparison.Ordinal);

        host.State.SetPerspective("paper-trail");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Paper Trail", workspace(), StringComparison.Ordinal);

        // 3. Dev Triage perspectives
        Assert.True(host.State.SwitchStarterPack("dev-triage"));
        await Task.Delay(100);
        PumpFrames(root);
        var devTriage = workspace();
        Assert.Contains("Engineering Inbox", devTriage, StringComparison.Ordinal);
        Assert.Contains("Correspondent Dossier", devTriage, StringComparison.Ordinal);
        Assert.DoesNotContain("Scopes", devTriage, StringComparison.Ordinal);

        host.State.SetPerspective("security");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Scam Shield Feed", workspace(), StringComparison.Ordinal);

        // 4. Finance & Receipts (AnnotationTable with columns & rows)
        Assert.True(host.State.SwitchStarterPack("finance-receipts"));
        await Task.Delay(100);
        PumpFrames(root);
        var finance = workspace();
        Assert.Contains("Annotations (finance.invoice)", finance, StringComparison.Ordinal);
        Assert.Contains("vendor", finance, StringComparison.Ordinal);
        Assert.Contains("amount", finance, StringComparison.Ordinal);
        Assert.Contains("invoiceNumber", finance, StringComparison.Ordinal);
        Assert.Contains("Stripe", finance, StringComparison.Ordinal);
        Assert.Contains("Cloudflare", finance, StringComparison.Ordinal);

        // 5. Undo restores previous pack's workspace panes
        Assert.True(host.State.Undo());
        await Task.Delay(100);
        PumpFrames(root);
        var undone = workspace();
        Assert.Contains("Engineering Inbox", undone, StringComparison.Ordinal);
        Assert.Contains("Correspondent Dossier", undone, StringComparison.Ordinal);
    }

    [Fact]
    public void FilterOutMailienFlags_PreservesAwAuiFlags()
    {
        var filtered = DesktopLaunchOptions.FilterOutMailienFlags(["--demo", "--software", "--mcp", "--devtools", "--background"]);
        Assert.Equal(["--software", "--devtools"], filtered);
    }
}
