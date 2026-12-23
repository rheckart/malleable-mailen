using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Shadcn;
using AwAUI.Text;
using AwAUI.Threading;
using AwAUI.UI;
using Mailien.AI;
using Mailien.Data;
using Mailien.Desktop;
using Mailien.Desktop.Components;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.Query;
using Mailien.Scripting;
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

        // Open Settings modal and check all 6 tabs
        host.State.OpenSettings("ai");
        await Task.Delay(100);
        PumpFrames(root);
        var settingsText = CollectAllText(root);
        Assert.Contains("AI Client", settingsText, StringComparison.Ordinal);
        Assert.Contains("Accounts", settingsText, StringComparison.Ordinal);
        Assert.Contains("Cloud & Sync", settingsText, StringComparison.Ordinal);
        Assert.Contains("Scam & MCP", settingsText, StringComparison.Ordinal);
        Assert.Contains("Spec / YAML", settingsText, StringComparison.Ordinal);
        Assert.Contains("Logs", settingsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ErrorToast_ClickingToastOrAction_OpensSettingsLogsTab()
    {
        var (root, host) = MountShell();
        await Task.Delay(50);
        PumpFrames(root);

        // 1. Clicking toast body opens Settings -> Logs and dismisses the toast
        host.ShowErrorToastWithLogsAction("Sync error", "Fastmail JMAP authentication failed (401)");
        PumpFrames(root);

        var toastBody = WalkAll(root)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-toast-click", StringComparison.Ordinal));
        Assert.NotNull(toastBody);
        root.Input.DispatchClick(toastBody!);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.True(host.State.IsSettingsOpen);
        Assert.Equal("logs", host.State.ActiveSettingsTab);
        Assert.Contains("OS Keyring / Secret Store", CollectAllText(root), StringComparison.Ordinal);

        // Close Settings, show another toast, and click "View Logs" action button
        host.State.ToggleSettings(false);
        PumpFrames(root);

        host.ShowErrorToastWithLogsAction("Sync failed", "Gmail API authentication failed (401)");
        PumpFrames(root);

        var viewLogsBtn = WalkAll(root)
            .FirstOrDefault(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                                 && string.Equals((e.TextContent ?? string.Empty).Trim(), "View Logs", StringComparison.Ordinal));
        Assert.NotNull(viewLogsBtn);
        root.Input.DispatchClick(viewLogsBtn!);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.True(host.State.IsSettingsOpen);
        Assert.Equal("logs", host.State.ActiveSettingsTab);
    }

    [Fact]
    public async Task SettingsLogsTab_DisplaysErrorLogsAndKeyringStatus_AndClearsLogs()
    {
        var (root, host) = MountShell();
        var settings = Assert.IsType<InMemorySettingsService>(host.Settings);
        settings.AddErrorLog(new UiErrorLogItem(
            Id: 0,
            Scope: "sync",
            Message: "Fastmail JMAP authentication failed (401)",
            Detail: "No Authorization header",
            CreatedAt: DateTimeOffset.UtcNow,
            AccountId: "acct-fm-1",
            Severity: "error"));

        host.State.OpenSettings("logs");
        await Task.Delay(100);
        PumpFrames(root);

        var text = CollectAllText(root);
        Assert.Contains("in-memory", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fastmail JMAP authentication failed (401)", text, StringComparison.Ordinal);
        Assert.Contains("No Authorization header", text, StringComparison.Ordinal);
        Assert.Contains("acct-fm-1", text, StringComparison.Ordinal);

        var clearBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Clear Logs", StringComparison.Ordinal));
        root.Input.DispatchClick(clearBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.Contains("No errors logged.", CollectAllText(root), StringComparison.Ordinal);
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

    [Fact]
    public async Task TopbarSearchInput_UsesOverflowHiddenClassAndShortPlaceholder()
    {
        var (root, _) = MountShell();
        await Task.Delay(50);
        PumpFrames(root);

        var searchInput = WalkAll(root)
            .OfType<InputElement>()
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-search-input", StringComparison.Ordinal));
        Assert.NotNull(searchInput);
        Assert.Contains("overflow-hidden", searchInput!.ClassName ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("Search mail...", searchInput.Placeholder);
    }

    [Fact]
    public async Task ThreadReader_RendersRichHtmlEmail_TogglesPlainText_AndShowsLoadImages()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        // Select PagerDuty thread from InMemoryUiDataAdapter (defaults to Starling viewer).
        host.State.SelectThread("th-pd-1");
        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(50);
            PumpFrames(root, 2);
            var starling = WalkAll(root).FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-starling-surface", StringComparison.Ordinal));
            if (starling is not null && Walk(starling).Any(e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase)))
                break;
        }

        var starlingSurface = WalkAll(root)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-starling-surface", StringComparison.Ordinal));
        Assert.NotNull(starlingSurface);
        Assert.Contains(Walk(starlingSurface!), e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase));

        // Switch to Native HTML renderer.
        var nativeBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Native", StringComparison.Ordinal));
        root.Input.DispatchClick(nativeBtn);
        await Task.Delay(50);
        PumpFrames(root);

        var surface = WalkAll(root)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        Assert.NotNull(surface);
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-link", StringComparison.Ordinal));
        Assert.Contains("Critical OUTAGE", CollectAllText(root), StringComparison.Ordinal);

        // Toggle to Plain Text mode.
        var plainBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Plain Text", StringComparison.Ordinal));
        root.Input.DispatchClick(plainBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.DoesNotContain(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        Assert.DoesNotContain(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-starling-surface", StringComparison.Ordinal));
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-message-body", StringComparison.Ordinal));

        // Switch back to Starling.
        var starlingBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Starling", StringComparison.Ordinal));
        root.Input.DispatchClick(starlingBtn);
        await Task.Delay(50);
        PumpFrames(root);
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-starling-surface", StringComparison.Ordinal));

        // Select newsletter thread (blocked remote image with alt="hero").
        host.State.SelectThread("th-news-1");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-starling-surface", StringComparison.Ordinal));
        Assert.Contains("Load Images", CollectAllText(root), StringComparison.Ordinal);

        var nativeBtn2 = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Native", StringComparison.Ordinal));
        root.Input.DispatchClick(nativeBtn2);
        await Task.Delay(50);
        PumpFrames(root);

        var newsText = CollectAllText(root);
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        Assert.Contains("Issue #114", newsText, StringComparison.Ordinal);
        Assert.Contains("[remote image blocked]", newsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreadReader_WithLocalCoreAdapterAndDemoSeed_RendersHtmlAndCollapsibleQuote()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        await DemoSeedProvider.SeedAsync(store);

        var syncEngine = new SyncEngine(store, []);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        using var http = new HttpClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, http), new ScamShieldAiAnalyzer(chat));
        var sanitizer = new HtmlEmailSanitizer();
        var lensRuntime = new LensRuntime();
        var demoOptions = new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false);
        var localAdapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, sanitizer, lensRuntime, demoOptions);

        _ = new HeadlessPlatform();
        var services = new ServiceCollection();
        services.AddMailienUiServices();
        services.AddSingleton<IMailienUiDataAdapter>(localAdapter);
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, demoOptions);

        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(Context.Provide(host, new MailienShell()));
        await Task.Delay(100);
        PumpFrames(root);

        host.State.SelectThread("demo_t_newsletter");
        await Task.Delay(150);
        PumpFrames(root);

        // Default mode is Starling with blocked-images banner.
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-starling-surface", StringComparison.Ordinal));
        Assert.Contains("Load Images", CollectAllText(root), StringComparison.Ordinal);

        // Switch to Native mode to verify AST rendering, tracking-pixel filtering, and collapsible quotes.
        var nativeBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Native", StringComparison.Ordinal));
        root.Input.DispatchClick(nativeBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        var text = CollectAllText(root);
        Assert.Contains("Systems Weekly #214", text, StringComparison.Ordinal);
        Assert.Contains("Show quoted text", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Earlier issue:", text, StringComparison.Ordinal);

        // Only the 600x120 banner produces a placeholder; the 1x1 tracking pixel produces none.
        var placeholders = WalkAll(root)
            .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-img-placeholder", StringComparison.Ordinal))
            .ToList();
        Assert.Single(placeholders);
        Assert.Contains("Systems Weekly Banner", placeholders[0].TextContent ?? string.Empty, StringComparison.Ordinal);

        // Expand top-level quote.
        var quoteBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Show quoted text", StringComparison.Ordinal));
        root.Input.DispatchClick(quoteBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.Contains("Earlier issue:", CollectAllText(root), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StarlingEmailRenderer_RendersHtmlDocument_MeasuresHeight_AndHitTestsLinks()
    {
        using var renderer = new StarlingEmailRenderer();
        const string html = """
            <html>
              <head>
                <title>SAFE_ORDER</title>
                <style>
                  body { margin: 0; padding: 0; font-family: sans-serif; }
                  a.cta { display: block; width: 220px; height: 60px; background: #f59e0b; color: #111; }
                </style>
              </head>
              <body>
                <script>document.title = 'PWNED';</script>
                <a class="cta" href="https://example.org/order">Track Order</a>
                <table>
                  <tr><th>Item</th><th>Qty</th></tr>
                  <tr><td>Widget</td><td>2</td></tr>
                </table>
              </body>
            </html>
            """;

        var (doc, error) = await renderer.RenderAsync(html, allowRemoteImages: false, paperSurface: true, viewportWidth: 640);
        try
        {
            Assert.Null(error);
            Assert.NotNull(doc);
            Assert.True(doc!.CssHeight >= 120);
            Assert.NotEqual("PWNED", doc.Page.Title);
            Assert.Equal("https://example.org/order", StarlingEmailRenderer.HitTestLinkHref(doc.Page, 60, 30));
        }
        finally
        {
            doc?.Dispose();
        }
    }

    [Fact]
    public void ReaderPane_TallStarlingAndNativeEmails_HaveScrollableVerticalOverflow()
    {
        var cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Mailien.Desktop", "Styles", "mailien-awaui.css"));
        Assert.True(File.Exists(cssPath), $"Missing stylesheet: {cssPath}");
        var css = File.ReadAllText(cssPath)
            .Replace("@import \"tailwindcss\";", string.Empty, StringComparison.Ordinal);

        var plat = new HeadlessPlatform();
        var disp = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = disp;
        var textEngine = new DefaultTextEngine(new FontCollection(), new OpenTypeShaper());

        void AssertScrollable(string label, Node innerSurface, double minContentHeight)
        {
            var win = plat.CreateWindow(new WindowOptions { Size = new Size(800f, 500f) });
            using var uiHost = new UIHost(win, new SoftwareRenderBackend(), textEngine, disp);
            uiHost.AddStyleSheet(css, "mailien-awaui.css");

            var sc = new ScrollController();
            var card = new Div
            {
                Class = "mln-aw-message-card",
                Children = new NodeList([innerSurface])
            };
            var paneBody = new Div
            {
                Class = "mln-aw-pane-body",
                ScrollController = sc,
                Children = new NodeList([card])
            };
            var pane = new Div
            {
                Class = "mln-aw-pane",
                Style = "width:800px;height:500px;",
                Children = new NodeList([paneBody])
            };

            uiHost.Mount(pane);
            for (int i = 0; i < 4; i++)
                uiHost.RunFrame();

            Assert.True(sc.ContentSize.Height > minContentHeight, $"{label}: expected ContentSize.Height > {minContentHeight}, got {sc.ContentSize.Height}");
            Assert.True(sc.MaxOffset.Y > 200, $"{label}: expected MaxOffset.Y > 200, got {sc.MaxOffset.Y}");

            var target = uiHost.Root.RootElement.Children[0].Children[0].Children[0];
            var wheelDown = new RawPointerEvent(
                RawPointerEventType.Wheel,
                PointerType.Mouse,
                1L,
                new Point(300f, 250f),
                PointerButtons.None,
                PointerButtons.None,
                KeyModifiers.None,
                TimeSpan.FromMilliseconds(20),
                0f,
                0f,
                -120f,
                false);
            uiHost.Root.Input.DispatchPointer(in wheelDown, target);
            uiHost.RunFrame();
            Assert.True(sc.OffsetY > 0, $"{label}: expected OffsetY > 0 after wheel down, got {sc.OffsetY}");
        }

        // 1. Native HTML email (60 paragraphs)
        var paragraphs = Enumerable.Range(1, 60)
            .Select(i => (Node)new Paragraph { Class = "mln-aw-html-p", Children = new NodeList([new Text($"Line {i} of a long email body")]) })
            .ToArray();
        var nativeSurface = new Div { Class = "mln-aw-html-surface", Children = new NodeList(paragraphs) };
        AssertScrollable("Native", nativeSurface, minContentHeight: 700);

        // 2. Starling rendered email image (720x1800)
        var pngRgba = new byte[720 * 1800 * 4];
        var bmp = Bitmap.FromRgbaUnpremultiplied(pngRgba, new PixelSize(720, 1800), PixelFormat.Rgba8888);
        var starlingImg = new Image
        {
            Source = ImageSource.FromBitmap(bmp),
            Class = "mln-aw-starling-img",
            Style = "width:100%;max-width:720px;height:auto;flex-shrink:0;"
        };
        var starlingSurface = new Div { Class = "mln-aw-starling-surface", Children = new NodeList([starlingImg]) };
        AssertScrollable("Starling", starlingSurface, minContentHeight: 1000);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task EmailImageLoader_FetchesAndCachesValidPng_AndRejectsSvgOr404()
    {
        var pngBytes = CreateSolidPngBytes(4, 4);
        using var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/ok.png", StringComparison.Ordinal))
            {
                var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngBytes) };
                res.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return res;
            }
            if (path.EndsWith("/bad.svg", StringComparison.Ordinal))
            {
                var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>", Encoding.UTF8, "image/svg+xml") };
                return res;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var loader = new EmailImageLoader(http, ownsClient: false);

        var first = await loader.LoadAsync("https://cdn.example/ok.png");
        var second = await loader.LoadAsync("https://cdn.example/ok.png");
        Assert.True(first.IsCompleted && first.Succeeded && first.Source is not null);
        Assert.True(second.IsCompleted && second.Succeeded && second.Source is not null);
        Assert.Equal(1, handler.RequestCount);

        var svg = await loader.LoadAsync("https://cdn.example/bad.svg");
        Assert.True(svg.IsCompleted);
        Assert.False(svg.Succeeded);

        var notFound = await loader.LoadAsync("https://cdn.example/missing.png");
        Assert.True(notFound.IsCompleted);
        Assert.False(notFound.Succeeded);
    }

    [Fact]
    public async Task HtmlEmailView_LoadsAllowedRemoteImageViaEmailImageLoader_IntoImgElement()
    {
        var pngBytes = CreateSolidPngBytes(4, 4);
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngBytes) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return res;
        });
        using var http = new HttpClient(handler);
        using var loader = new EmailImageLoader(http, ownsClient: false);

        _ = new HeadlessPlatform();
        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(new HtmlEmailView
        {
            Html = "<p>Banner:</p><img src=\"https://cdn.example/banner.png\" alt=\"Banner\" width=\"120\" height=\"40\" />",
            PaperSurface = true,
            ImageLoader = loader
        });

        for (int i = 0; i < 10; i++)
        {
            PumpFrames(root, 4);
            if (WalkAll(root).Any(e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase)))
                break;
            await Task.Delay(25);
        }

        Assert.Contains(WalkAll(root), e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-img-placeholder", StringComparison.Ordinal));
        Assert.Equal(1, handler.RequestCount);
    }

    private static byte[] CreateSolidPngBytes(int width, int height)
    {
        static uint Crc32(ReadOnlySpan<byte> data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            return ~crc;
        }

        static void WriteBigEndianUInt32(Stream s, uint v)
        {
            s.WriteByte((byte)(v >> 24));
            s.WriteByte((byte)(v >> 16));
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)v);
        }

        static void WriteChunk(Stream s, string type, byte[] data)
        {
            WriteBigEndianUInt32(s, (uint)data.Length);
            var typeBytes = Encoding.ASCII.GetBytes(type);
            var crcBuf = new byte[typeBytes.Length + data.Length];
            Buffer.BlockCopy(typeBytes, 0, crcBuf, 0, typeBytes.Length);
            Buffer.BlockCopy(data, 0, crcBuf, typeBytes.Length, data.Length);
            s.Write(typeBytes, 0, typeBytes.Length);
            s.Write(data, 0, data.Length);
            WriteBigEndianUInt32(s, Crc32(crcBuf));
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        using (var ihdr = new MemoryStream())
        {
            WriteBigEndianUInt32(ihdr, (uint)width);
            WriteBigEndianUInt32(ihdr, (uint)height);
            ihdr.WriteByte(8); // bit depth
            ihdr.WriteByte(6); // RGBA
            ihdr.WriteByte(0); // compression
            ihdr.WriteByte(0); // filter
            ihdr.WriteByte(0); // interlace
            WriteChunk(ms, "IHDR", ihdr.ToArray());
        }

        var raw = new byte[height * (1 + width * 4)];
        for (int y = 0; y < height; y++)
        {
            var row = y * (1 + width * 4);
            raw[row] = 0; // filter None
            for (int x = 0; x < width; x++)
            {
                var p = row + 1 + x * 4;
                raw[p] = 0x22;
                raw[p + 1] = 0x88;
                raw[p + 2] = 0xEE;
                raw[p + 3] = 0xFF;
            }
        }

        byte[] idat;
        using (var compressed = new MemoryStream())
        {
            using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            idat = compressed.ToArray();
        }
        WriteChunk(ms, "IDAT", idat);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }
}
