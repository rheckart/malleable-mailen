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
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Shadcn;
using AwAUI.Text;
using AwAUI.Threading;
using AwAUI.UI;
using Mailien.AI;
using Mailien.Data;
using Mailien.Desktop.Components;
using Mailien.Domain;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.Query;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.Desktop.Tests;

[Collection("DesktopClipboard")]
public sealed class MailienAwAuiSmokeTests
{
    sealed class ImmediateDispatcher : IDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    static MailienAwAuiSmokeTests() => ShadcnTheme.Register();

    static (UIRoot Root, MailienAwAuiHost Host) MountShell()
    {
        _ = new HeadlessPlatform();
        var services = new ServiceCollection();
        _ = services.AddMailienUiServices();
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false));

        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(Context.Provide(host, new MailienShell()));
        PumpFrames(root);
        return (root, host);
    }

    static void PumpFrames(UIRoot root, int count = 6)
    {
        for (int i = 0; i < count; i++)
            root.RunFrame();
    }

    static IEnumerable<Element> Walk(Element element)
    {
        yield return element;
        foreach (var child in element.Children)
        {
            foreach (var d in Walk(child))
                yield return d;
        }
    }

    static string CollectText(Element root) => root.TextContent ?? string.Empty;

    static IEnumerable<Element> WalkAll(UIRoot root)
    {
        foreach (var e in Walk(root.RootElement))
            yield return e;
        if (root.Overlay?.Element is { } overlay && !ReferenceEquals(overlay, root.RootElement))
        {
            foreach (var e in Walk(overlay))
                yield return e;
        }
    }

    static string CollectAllText(UIRoot root)
    {
        string baseText = CollectText(root.RootElement);
        return root.Overlay?.Element is { } overlay && !ReferenceEquals(overlay, root.RootElement)
            ? baseText + "\n" + CollectText(overlay)
            : baseText;
    }

    static void ReplaceInputText(UIRoot root, InputElement input, string newText)
    {
        _ = input.Focus();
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
        string text = CollectText(root.RootElement);

        Assert.Contains("Mailien", text, StringComparison.Ordinal);
        Assert.Contains("AwAUI", text, StringComparison.Ordinal);
        Assert.Contains("Classic Omamail", text, StringComparison.Ordinal);
        Assert.Contains("Settings", text, StringComparison.Ordinal);
        Assert.Contains(allElements, e => string.Equals(e.GetAttribute("data-slot"), "context-menu-trigger", StringComparison.Ordinal));

        // Open Settings modal and check all 6 tabs
        host.State.OpenSettings("ai");
        await Task.Delay(100);
        PumpFrames(root);
        string settingsText = CollectAllText(root);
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
        _ = root.Input.DispatchClick(toastBody!);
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
        _ = root.Input.DispatchClick(viewLogsBtn!);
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

        string text = CollectAllText(root);
        Assert.Contains("in-memory", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fastmail JMAP authentication failed (401)", text, StringComparison.Ordinal);
        Assert.Contains("No Authorization header", text, StringComparison.Ordinal);
        Assert.Contains("acct-fm-1", text, StringComparison.Ordinal);

        var clearBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Clear Logs", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(clearBtn);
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

        string text = CollectAllText(root);
        Assert.Contains("Spec / YAML", text, StringComparison.Ordinal);
        Assert.Contains("Valid WorkspaceSpec", text, StringComparison.Ordinal);
        Assert.Contains("Persisted Revision History", text, StringComparison.Ordinal);

        var editor = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-yaml-editor", StringComparison.Ordinal));

        Assert.Contains("name: Classic Omamail", editor.Value, StringComparison.Ordinal);

        // 1. Invalid YAML triggers live validation error
        ReplaceInputText(root, editor, "specVersion: 99\nperspectives: []\n");
        string invalidText = CollectAllText(root);
        Assert.Contains("MLNSPEC001", invalidText, StringComparison.Ordinal);
        Assert.Contains("MLNSPEC010", invalidText, StringComparison.Ordinal);

        // 2. Valid edited YAML applies cleanly and updates live workspace
        string editedYaml = host.State.ActiveSpecYaml.Replace("name: Classic Omamail", "name: Custom YAML Workspace", StringComparison.Ordinal);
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
        _ = root.Input.DispatchClick(applyBtn);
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
        _ = root.Input.DispatchClick(restoreBtn);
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
        string dbPath = Path.Combine(Path.GetTempPath(), $"mailien-awaui-restart-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store1 = new LocalDbStore(dbPath))
            {
                await store1.InitializeAsync();
                var state1 = new WorkspaceStateService(localStore: store1);
                await state1.LoadPersistedRevisionsAsync();

                string updatedYaml = state1.ActiveSpecYaml.Replace(
                    "name: Classic Omamail",
                    "name: Restart Persistent Workspace",
                    StringComparison.Ordinal);
                var result = state1.ApplySpecYaml(updatedYaml, "Persist across restart", "yaml-editor");
                Assert.True(result.IsValid);
                await state1.FlushPersistenceAsync();
            }

            await using var store2 = new LocalDbStore(dbPath);
            await store2.InitializeAsync();
            var state2 = new WorkspaceStateService(localStore: store2);
            await state2.LoadPersistedRevisionsAsync();

            Assert.Equal("Restart Persistent Workspace", state2.ActiveSpec.Metadata.Name);
            Assert.Equal(2, state2.History.Count);
            Assert.Equal("Persist across restart", state2.History[state2.HistoryIndex].Summary);
            Assert.Equal("yaml-editor", state2.History[state2.HistoryIndex].Source);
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
        _ = root.Input.DispatchClick(menuItem!);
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

    static void TryDelete(string path)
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
        string Workspace() => CollectText(Walk(root.RootElement).First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-workspace", StringComparison.Ordinal)));

        string classicMail = Workspace();
        Assert.Contains("Scopes", classicMail, StringComparison.Ordinal);
        Assert.Contains("Inbox", classicMail, StringComparison.Ordinal);

        host.State.SetPerspective("calendar");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Calendar", Workspace(), StringComparison.Ordinal);
        Assert.DoesNotContain("Scopes", Workspace(), StringComparison.Ordinal);

        host.State.SetPerspective("contacts");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Contacts", Workspace(), StringComparison.Ordinal);

        // 2. HEY Screener perspectives
        Assert.True(host.State.SwitchStarterPack("hey-screener"));
        await Task.Delay(100);
        PumpFrames(root);
        string heyImbox = Workspace();
        Assert.Contains("Imbox", heyImbox, StringComparison.Ordinal);

        host.State.SetPerspective("feed");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("The Feed", Workspace(), StringComparison.Ordinal);

        host.State.SetPerspective("paper-trail");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Paper Trail", Workspace(), StringComparison.Ordinal);

        // 3. Dev Triage perspectives
        Assert.True(host.State.SwitchStarterPack("dev-triage"));
        await Task.Delay(100);
        PumpFrames(root);
        string devTriage = Workspace();
        Assert.Contains("Engineering Inbox", devTriage, StringComparison.Ordinal);
        Assert.Contains("Correspondent Dossier", devTriage, StringComparison.Ordinal);
        Assert.DoesNotContain("Scopes", devTriage, StringComparison.Ordinal);

        host.State.SetPerspective("security");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains("Scam Shield Feed", Workspace(), StringComparison.Ordinal);

        // 4. Finance & Receipts (AnnotationTable with columns & rows)
        Assert.True(host.State.SwitchStarterPack("finance-receipts"));
        await Task.Delay(100);
        PumpFrames(root);
        string finance = Workspace();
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
        string undone = Workspace();
        Assert.Contains("Engineering Inbox", undone, StringComparison.Ordinal);
        Assert.Contains("Correspondent Dossier", undone, StringComparison.Ordinal);
    }

    [Fact]
    public void FilterOutMailienFlags_PreservesAwAuiFlags()
    {
        string[] filtered = DesktopLaunchOptions.FilterOutMailienFlags(["--demo", "--software", "--mcp", "--devtools", "--background"]);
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

        // Select PagerDuty thread from InMemoryUiDataAdapter (defaults to Native HTML viewer).
        host.State.SelectThread("th-pd-1");
        await Task.Delay(100);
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
        _ = root.Input.DispatchClick(plainBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.DoesNotContain(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-message-body", StringComparison.Ordinal));

        // Switch back to Native.
        var nativeBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Native", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(nativeBtn);
        await Task.Delay(50);
        PumpFrames(root);
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));

        // Select newsletter thread (blocked remote image with alt="hero").
        host.State.SelectThread("th-news-1");
        await Task.Delay(100);
        PumpFrames(root);
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        Assert.Contains("Load Images", CollectAllText(root), StringComparison.Ordinal);

        string newsText = CollectAllText(root);
        Assert.Contains("Issue #114", newsText, StringComparison.Ordinal);
        Assert.Contains("[remote image blocked]", newsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreadReader_WithLocalCoreAdapterAndDemoSeed_RendersHtmlAndCollapsibleQuote()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        _ = await DemoSeedProvider.SeedAsync(store);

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
        _ = services.AddMailienUiServices();
        _ = services.AddSingleton<IMailienUiDataAdapter>(localAdapter);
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

        // Default mode is Native with blocked-images banner, AST rendering, tracking-pixel filtering, and collapsible quotes.
        Assert.Contains(WalkAll(root), e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        Assert.Contains("Load Images", CollectAllText(root), StringComparison.Ordinal);

        string text = CollectAllText(root);
        Assert.Contains("Systems Weekly #214", text, StringComparison.Ordinal);
        Assert.Contains("Show quoted text", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Earlier issue:", text, StringComparison.Ordinal);

        // Only the 600x120 banner produces a placeholder; the 1x1 tracking pixel produces none.
        var placeholders = WalkAll(root)
            .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-img-placeholder", StringComparison.Ordinal))
            .ToList();
        _ = Assert.Single(placeholders);
        Assert.Contains("Systems Weekly Banner", placeholders[0].TextContent ?? string.Empty, StringComparison.Ordinal);

        // Expand top-level quote.
        var quoteBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Show quoted text", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(quoteBtn);
        await Task.Delay(50);
        PumpFrames(root);

        Assert.Contains("Earlier issue:", CollectAllText(root), StringComparison.Ordinal);
    }

    [Fact]
    public void ReaderPane_TallNativeEmail_HasScrollableVerticalOverflow()
    {
        string cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Mailien.Desktop", "Styles", "mailien-awaui.css"));
        Assert.True(File.Exists(cssPath), $"Missing stylesheet: {cssPath}");
        string css = File.ReadAllText(cssPath)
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
                Children = [with([innerSurface])]
            };
            var paneBody = new Div
            {
                Class = "mln-aw-pane-body",
                ScrollController = sc,
                Children = [with([card])]
            };
            var pane = new Div
            {
                Class = "mln-aw-pane",
                Style = "width:800px;height:500px;",
                Children = [with([paneBody])]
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
            .Select(i => (Node)new Paragraph { Class = "mln-aw-html-p", Children = [with([new Text($"Line {i} of a long email body")])] })
            .ToArray();
        var nativeSurface = new Div { Class = "mln-aw-html-surface", Children = [with(paragraphs)] };
        AssertScrollable("Native", nativeSurface, minContentHeight: 700);
    }

    sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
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
        byte[] pngBytes = CreateSolidPngBytes(4, 4);
        using var handler = new StubHttpMessageHandler(req =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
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
        byte[] pngBytes = CreateSolidPngBytes(4, 4);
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

        // Verify images in Native mode never stretch horizontally (use object-fit:contain + align-self).
        var imgEl = WalkAll(root).First(e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("object-fit:contain", imgEl.InlineStyle ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("align-self:flex-start", imgEl.InlineStyle ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HtmlEmailView_CentersMarketingBannerLinkedLogoAndHeadlineFromStyleSheet()
    {
        byte[] pngBytes = CreateSolidPngBytes(140, 28);
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngBytes) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return res;
        });
        using var http = new HttpClient(handler);
        using var loader = new EmailImageLoader(http, ownsClient: false);

        const string rawHtml = """
            <html>
              <head>
                <style>
                  .banner { background-color: #f8f9fa; padding: 14px 20px; border-radius: 12px; text-align: center; }
                  .headline { font-size: 36px; font-weight: 700; text-align: center; }
                </style>
              </head>
              <body>
                <table width="100%">
                  <tr>
                    <td align="center">
                      <table width="600">
                        <tr><td class="banner">You have $15.00 in Google Store credit.</td></tr>
                        <tr><td align="center"><a href="https://store.google.com"><img src="https://cdn.example/logo.png" alt="Google Store" width="140" /></a></td></tr>
                        <tr><td class="headline">These deals won't be around much longer.</td></tr>
                      </table>
                    </td>
                  </tr>
                </table>
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(rawHtml, allowRemoteImages: true);

        _ = new HeadlessPlatform();
        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(new HtmlEmailView
        {
            Html = sanitized.Html,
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

        // 1. Linked logo renders inside a centered flex block with centered img
        var linkBlock = WalkAll(root).FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-link-block", StringComparison.Ordinal));
        Assert.NotNull(linkBlock);
        Assert.Contains("align-items:center", linkBlock!.InlineStyle ?? string.Empty, StringComparison.Ordinal);

        var logoImg = WalkAll(root).First(e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("align-self:center", logoImg.InlineStyle ?? string.Empty, StringComparison.Ordinal);

        // 2. Headline paragraph receives centered alignment and large font size/line-height
        var headlinePara = WalkAll(root)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-p", StringComparison.Ordinal)
                                 && CollectText(e).Contains("These deals won't be around much longer.", StringComparison.Ordinal));
        Assert.NotNull(headlinePara);
        Assert.Contains("text-align:center", headlinePara!.InlineStyle ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("font-size:36px", headlinePara.InlineStyle ?? string.Empty, StringComparison.Ordinal);

        // 3. Banner block has rounded corners and padding
        var bannerBlock = WalkAll(root)
            .FirstOrDefault(e => (e.InlineStyle ?? string.Empty).Contains("border-radius:12px", StringComparison.Ordinal));
        Assert.NotNull(bannerBlock);
        Assert.Contains("padding:14px 20px 14px 20px", bannerBlock!.InlineStyle ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HtmlEmailView_TwoColumnProductCards_ImagesLayoutInsideColumns()
    {
        string cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Mailien.Desktop", "Styles", "mailien-awaui.css"));
        string css = File.ReadAllText(cssPath)
            .Replace("@import \"tailwindcss\";", string.Empty, StringComparison.Ordinal);

        byte[] pngSquare = CreateSolidPngBytes(1200, 1200);
        byte[] pngWide = CreateSolidPngBytes(600, 400);
        using var handler = new StubHttpMessageHandler(req =>
        {
            byte[] bytes = (req.RequestUri?.AbsolutePath ?? string.Empty).EndsWith("/p2.png", StringComparison.Ordinal)
                ? pngWide
                : pngSquare;
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return res;
        });
        using var http = new HttpClient(handler);
        using var loader = new EmailImageLoader(http, ownsClient: false);

        const string rawHtml = """
            <html>
              <head>
                <style>
                  * { border: none; margin: 0; padding: 0; font-family: "Google Sans", Arial, sans-serif; text-decoration: none; }
                  img { display: block; max-width: 100%; }
                  .shell__body { background: #FFFFFF; width: 720px; margin: 0 auto; }
                  .image img, .image a { width: 100%; max-width: 100%; height: 100%; max-height: 100%; display: block; cursor: initial; }
                  .lco_promotions { padding: 20px 22px; }
                  .lco_promotions .card { background: #F8F9FA; height: 100%; width: 328px; border-radius: 12px; }
                  .lco_promotions .spacer { width: 20px; }
                  .lco_promotions .card__copy { padding: 24px 16px 0; }
                </style>
              </head>
              <body>
                <div class="shell__body">
                  <div class="lco_promotions">
                    <table role="presentation" height="0" valign="top">
                      <tr>
                        <td class="column">
                          <table class="card" role="presentation">
                            <tr><td><div class="image "><a href="https://store.google.com/1"><img src="https://cdn.example/p1.png" alt="Phone 1" /></a></div></td></tr>
                            <tr><td><div class="card__copy"><h6>Pixel 10</h6></div></td></tr>
                          </table>
                        </td>
                        <td class="column"><div class="spacer"></div></td>
                        <td class="column">
                          <table class="card" role="presentation">
                            <tr><td><div class="image "><a href="https://store.google.com/2"><img src="https://cdn.example/p2.png" alt="Phone 2" width="600" /></a></div></td></tr>
                            <tr><td><div class="card__copy"><h6>Pixel 10 Pro</h6></div></td></tr>
                          </table>
                        </td>
                      </tr>
                    </table>
                  </div>
                </div>
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(rawHtml, allowRemoteImages: true);

        var plat = new HeadlessPlatform();
        var disp = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = disp;
        var textEngine = new DefaultTextEngine(new FontCollection(), new OpenTypeShaper());
        var win = plat.CreateWindow(new WindowOptions { Size = new Size(800f, 900f) });
        using var uiHost = new UIHost(win, new SoftwareRenderBackend(), textEngine, disp);
        uiHost.AddStyleSheet(css, "mailien-awaui.css");

        _ = await loader.LoadAsync("https://cdn.example/p1.png");
        _ = await loader.LoadAsync("https://cdn.example/p2.png");

        uiHost.Mount(new Div
        {
            Style = "width:800px;height:900px;display:flex;flex-direction:column;",
            Children = [with([
                new HtmlEmailView
                {
                    Html = sanitized.Html,
                    PaperSurface = true,
                    ImageLoader = loader
                }
            ])]
        });

        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();

        var imgs = WalkAll(uiHost.Root)
            .Where(e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(2, imgs.Count);

        string diag = string.Join("\n", WalkAll(uiHost.Root).Select(e =>
            $"{e.Tag}.{e.ClassName} rect=({e.BoundingRect.X:0},{e.BoundingRect.Y:0},{e.BoundingRect.Width:0}x{e.BoundingRect.Height:0}) style='{e.InlineStyle}'"));
        // 1200x1200 image in ~333px column must scale proportionally (~333x333), NOT 333x1200.
        Assert.True(imgs[0].BoundingRect.Width is >= 250 and <= 360, diag);
        Assert.True(Math.Abs(imgs[0].BoundingRect.Width - imgs[0].BoundingRect.Height) <= 4f, diag);
        // 600x400 image with width="600" in ~333px column must scale proportionally (~333x222), NOT 333x400.
        Assert.True(imgs[1].BoundingRect.Width is >= 250 and <= 360, diag);
        float expectedH = imgs[1].BoundingRect.Width * (400f / 600f);
        Assert.True(Math.Abs(imgs[1].BoundingRect.Height - expectedH) <= 4f, diag);
    }

    [Fact]
    public async Task HtmlEmailView_BulletTablesCtaNavSocialStripAndRealList_LayoutCleanly()
    {
        string cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Mailien.Desktop", "Styles", "mailien-awaui.css"));
        string css = File.ReadAllText(cssPath)
            .Replace("@import \"tailwindcss\";", string.Empty, StringComparison.Ordinal);

        byte[] iconPng = CreateSolidPngBytes(32, 32);
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(iconPng) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return res;
        });
        using var http = new HttpClient(handler);
        using var loader = new EmailImageLoader(http, ownsClient: false);

        string[] iconUrls =
        [
            "https://cdn.example/icon1.png",
            "https://cdn.example/icon2.png",
            "https://cdn.example/icon3.png",
            "https://cdn.example/icon4.png",
            "https://cdn.example/icon5.png"
        ];
        foreach (string url in iconUrls)
            _ = await loader.LoadAsync(url);

        const string rawHtml = """
            <html>
              <head>
                <style>
                  th { font-weight: normal; }
                </style>
              </head>
              <body>
                <table width="100%" align="center" cellpadding="0" cellspacing="0" border="0">
                  <tr>
                    <td>
                      <table width="600" align="center" cellpadding="0" cellspacing="0" border="0" style="background-color:#ffffff;">
                        <tr>
                          <td style="padding:20px 28px;text-align:left;">
                            <p>Your plan will auto-renew in <strong>5 days</strong>.</p>
                            <table cellpadding="0" cellspacing="0" border="0" width="100%">
                              <tr>
                                <td style="padding-right:8px;vertical-align:top;font-size:16px;"><p>&bull;</p></td>
                                <td style="font-size:16px;"><p>Your new cycle will begin on <strong>January 4, 2027</strong>.</p></td>
                              </tr>
                              <tr>
                                <td style="padding-right:8px;vertical-align:top;font-size:16px;"><p>&bull;</p></td>
                                <td style="font-size:16px;"><p><strong>$44</strong> will be charged on <strong>January 2, 2027</strong>.</p></td>
                              </tr>
                              <tr>
                                <td style="padding-right:8px;vertical-align:top;font-size:16px;"><p>&bull;</p></td>
                                <td style="font-size:16px;"><p>Each monthly billing cycle is 30 days long.</p></td>
                              </tr>
                            </table>
                            <ul>
                              <li>Native unordered list item inside a left-aligned cell.</li>
                            </ul>
                          </td>
                        </tr>
                        <tr>
                          <td style="padding:20px 0;text-align:center;">
                            <table align="center" cellpadding="0" cellspacing="0" border="0" style="background-color:#1D5FF6;border-radius:5px;">
                              <tr>
                                <td style="padding:16px 32px;text-align:center;font-size:18px;font-weight:bold;text-transform:uppercase;">
                                  <a href="https://example.org/line" style="color:#ffffff;text-decoration:none;text-transform:uppercase;">go to my line</a>
                                </td>
                              </tr>
                            </table>
                          </td>
                        </tr>
                        <tr>
                          <td style="padding-top:12px;">
                            <table align="center" cellpadding="0" cellspacing="0" border="0">
                              <tr>
                                <th style="text-align:center;font-size:14px;"><p><a href="https://example.org/dash">Dashboard</a></p></th>
                                <th style="text-align:center;font-size:14px;padding-left:12px;padding-right:12px;"><p>|</p></th>
                                <th style="text-align:center;font-size:14px;"><p><a href="https://example.org/help">Help Center</a></p></th>
                                <th style="text-align:center;font-size:14px;padding-left:12px;padding-right:12px;"><p>|</p></th>
                                <th style="text-align:center;font-size:14px;"><p><a href="https://example.org/chat">Chat</a></p></th>
                              </tr>
                            </table>
                          </td>
                        </tr>
                        <tr>
                          <td align="center" style="padding:16px 0;">
                            <table cellpadding="0" cellspacing="0" border="0">
                              <tr>
                                <td style="padding:0 6px;"><a href="https://example.org/1"><img src="https://cdn.example/icon1.png" height="32" alt="Social 1" style="height:32px;width:auto;" /></a></td>
                                <td style="padding:0 6px;"><a href="https://example.org/2"><img src="https://cdn.example/icon2.png" height="32" alt="Social 2" style="height:32px;width:auto;" /></a></td>
                                <td style="padding:0 6px;"><a href="https://example.org/3"><img src="https://cdn.example/icon3.png" height="32" alt="Social 3" style="height:32px;width:auto;" /></a></td>
                                <td style="padding:0 6px;"><a href="https://example.org/4"><img src="https://cdn.example/icon4.png" height="32" alt="Social 4" style="height:32px;width:auto;" /></a></td>
                                <td style="padding:0 6px;"><a href="https://example.org/5"><img src="https://cdn.example/icon5.png" height="32" alt="Social 5" style="height:32px;width:auto;" /></a></td>
                              </tr>
                            </table>
                          </td>
                        </tr>
                      </table>
                    </td>
                  </tr>
                </table>
              </body>
            </html>
            """;

        var sanitized = new HtmlEmailSanitizer().Sanitize(rawHtml, allowRemoteImages: true);

        var plat = new HeadlessPlatform();
        var disp = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = disp;
        var textEngine = new DefaultTextEngine(new FontCollection(), new OpenTypeShaper());
        var win = plat.CreateWindow(new WindowOptions { Size = new Size(800f, 1200f) });
        using var uiHost = new UIHost(win, new SoftwareRenderBackend(), textEngine, disp);
        uiHost.AddStyleSheet(css, "mailien-awaui.css");

        uiHost.Mount(new Div
        {
            Style = "width:800px;height:1200px;display:flex;flex-direction:column;",
            Children = [with([
                new HtmlEmailView
                {
                    Html = sanitized.Html,
                    PaperSurface = true,
                    ImageLoader = loader
                }
            ])]
        });

        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();

        var allElements = WalkAll(uiHost.Root).ToList();
        string diag = string.Join("\n", allElements.Select(e =>
            $"{e.Tag}.{e.ClassName} rect=({e.BoundingRect.X:0},{e.BoundingRect.Y:0},{e.BoundingRect.Width:0}x{e.BoundingRect.Height:0}) style='{e.InlineStyle}' text='{CollectText(e).Replace("\n", " ", StringComparison.Ordinal)}'"));

        // 1. Bullet table rows keep narrow bullet cell adjacent to wide text cell on the same Y.
        var bulletRows = allElements
            .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-layout-tr", StringComparison.Ordinal)
                        && e.Children.Count == 2
                        && CollectText(e.Children[0]).Trim() == "•")
            .ToList();
        Assert.Equal(3, bulletRows.Count);
        foreach (var row in bulletRows)
        {
            var bulletRect = row.Children[0].BoundingRect;
            var textRect = row.Children[1].BoundingRect;
            Assert.True(bulletRect.Width is > 0 and <= 48f, diag);
            Assert.True(textRect.X - bulletRect.X <= 48f, diag);
            Assert.True(textRect.Width >= 350f, diag);
            Assert.True(Math.Abs(textRect.Y - bulletRect.Y) <= 4f, diag);
        }

        // 2. CTA button link preserves text-decoration:none + text-transform:uppercase and shrinks/centers inside 600px card.
        var ctaLink = allElements.FirstOrDefault(e =>
            (e.ClassName ?? string.Empty).Contains("mln-aw-html-link", StringComparison.Ordinal)
            && CollectText(e).Contains("go to my line", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(ctaLink);
        Assert.Contains("text-decoration:none", ctaLink!.InlineStyle ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("text-transform:uppercase", ctaLink.InlineStyle ?? string.Empty, StringComparison.Ordinal);

        var card = allElements.FirstOrDefault(e => (e.InlineStyle ?? string.Empty).Contains("max-width:600px", StringComparison.Ordinal));
        Assert.NotNull(card);
        var ctaBox = allElements.FirstOrDefault(e =>
            (e.ClassName ?? string.Empty).Contains("mln-aw-html-shrink", StringComparison.Ordinal)
            && (e.InlineStyle ?? string.Empty).Contains("rgba(29, 95, 246, 1)", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(ctaBox);
        Assert.True(ctaBox!.BoundingRect.Width is >= 100f and <= 360f, diag);
        float cardCenterX = card!.BoundingRect.X + (card.BoundingRect.Width / 2f);
        float ctaCenterX = ctaBox.BoundingRect.X + (ctaBox.BoundingRect.Width / 2f);
        Assert.True(Math.Abs(ctaCenterX - cardCenterX) <= 12f, diag);

        // 3. Single-row <th> nav bar renders without data table classes, aligned on one Y row, narrow separators.
        Assert.DoesNotContain(allElements, e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-table", StringComparison.Ordinal));
        Assert.DoesNotContain(allElements, e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-th", StringComparison.Ordinal));
        var navRow = allElements.FirstOrDefault(e =>
            (e.ClassName ?? string.Empty).Contains("mln-aw-html-compact-row", StringComparison.Ordinal)
            && e.Children.Count == 5
            && CollectText(e).Contains("Dashboard", StringComparison.Ordinal));
        Assert.NotNull(navRow);
        float navY = navRow!.Children[0].BoundingRect.Y;
        foreach (var cell in navRow.Children)
        {
            Assert.True(Math.Abs(cell.BoundingRect.Y - navY) <= 4f, diag);
            if (CollectText(cell).Trim() == "|")
                Assert.True(cell.BoundingRect.Width <= 60f, diag);
        }

        // 4. Five-icon social strip lays out as a compact centered horizontal row.
        var socialImgs = allElements
            .Where(e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(5, socialImgs.Count);
        float imgY = socialImgs[0].BoundingRect.Y;
        foreach (var img in socialImgs)
            Assert.True(Math.Abs(img.BoundingRect.Y - imgY) <= 4f, diag);
        float clusterLeft = socialImgs.Min(i => i.BoundingRect.X);
        float clusterRight = socialImgs.Max(i => i.BoundingRect.X + i.BoundingRect.Width);
        Assert.True(clusterRight - clusterLeft < 320f, diag);

        // 5. Real <ul><li> inside left-aligned cell stays full width with narrow marker and wide body on same Y.
        var liMarker = allElements.FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-li-marker", StringComparison.Ordinal));
        var liBody = allElements.FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-li-body", StringComparison.Ordinal));
        Assert.NotNull(liMarker);
        Assert.NotNull(liBody);
        Assert.True(liMarker!.BoundingRect.Width is > 0 and <= 40f, diag);
        Assert.True(liBody!.BoundingRect.Width >= 350f, diag);
        Assert.True(Math.Abs(liBody.BoundingRect.Y - liMarker.BoundingRect.Y) <= 4f, diag);
    }

    [Fact]
    public async Task AppIcon_LoadsEmbeddedWindowBitmap_AndRendersInTopbar()
    {
        var bmp = MailienAppIcon.LoadWindowBitmap();
        Assert.NotNull(bmp);
        Assert.Equal(256, bmp!.Size.Width);
        Assert.Equal(256, bmp.Size.Height);
        Assert.NotNull(MailienAppIcon.TopbarImageSource);

        var (root, _) = MountShell();
        await Task.Delay(50);
        PumpFrames(root);

        var brandImg = WalkAll(root)
            .FirstOrDefault(e => string.Equals(e.Tag, "img", StringComparison.OrdinalIgnoreCase)
                                 && (e.ClassName ?? string.Empty).Contains("mln-aw-brand-icon", StringComparison.Ordinal));
        Assert.NotNull(brandImg);
    }

    [Fact]
    public async Task InboxAndReader_DisplayUserLabels_AndCopyCodeWritesToClipboard()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        _ = await DemoSeedProvider.SeedAsync(store);

        // Attach a nested user label to the OTP message in Inbox so both labels & Copy code are verified.
        var otpMsg = (await store.GetMessageAsync("demo_m_otp"))!;
        await store.UpsertMessagesAsync([otpMsg with { Labels = ["inbox", "Animals/Embrace Pet Insurance"] }]);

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
        _ = services.AddMailienUiServices();
        _ = services.AddSingleton<IMailienUiDataAdapter>(localAdapter);
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, demoOptions);
        Assert.True(host.State.SwitchStarterPack("auto-label-inbox"));

        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(Context.Provide(host, new MailienShell()));
        await Task.Delay(120);
        PumpFrames(root);

        // User label chip renders on the Inbox thread row and in the reader once selected.
        host.State.SelectThread("demo_t_otp");
        await Task.Delay(120);
        PumpFrames(root);

        var labelChips = WalkAll(root)
            .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-label-chip", StringComparison.Ordinal))
            .Select(CollectText)
            .ToList();
        Assert.Contains("Animals/Embrace Pet Insurance", labelChips);
        Assert.DoesNotContain("inbox", labelChips, StringComparer.OrdinalIgnoreCase);

        // Clicking "Copy code" invokes DesktopClipboard with the extracted OTP code.
        string? copied = null;
        DesktopClipboard.CopyHandlerOverride = text =>
        {
            copied = text;
            return (true, null);
        };
        try
        {
            var copyBtn = WalkAll(root)
                .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                            && string.Equals((e.TextContent ?? string.Empty).Trim(), "Copy code", StringComparison.Ordinal));
            _ = root.Input.DispatchClick(copyBtn);
            await Task.Delay(80);
            PumpFrames(root);

            Assert.Equal("482913", copied);
        }
        finally
        {
            DesktopClipboard.CopyHandlerOverride = null;
        }
    }

    [Fact]
    public async Task Reader_CopyCodeAndDeleteEmail_CopiesCodeMovesToTrashAndAdvancesSelection()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        _ = await DemoSeedProvider.SeedAsync(store);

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
        _ = services.AddMailienUiServices();
        _ = services.AddSingleton<IMailienUiDataAdapter>(localAdapter);
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, demoOptions);
        Assert.True(host.State.SwitchStarterPack("auto-label-inbox"));

        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(Context.Provide(host, new MailienShell()));
        await Task.Delay(120);
        PumpFrames(root);

        host.State.SelectThread("demo_t_otp");
        await Task.Delay(120);
        PumpFrames(root);

        string? copied = null;
        DesktopClipboard.CopyHandlerOverride = text =>
        {
            copied = text;
            return (true, null);
        };
        try
        {
            var deleteBtn = WalkAll(root)
                .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                            && string.Equals((e.TextContent ?? string.Empty).Trim(), "Copy Code and Delete Email", StringComparison.Ordinal));
            _ = root.Input.DispatchClick(deleteBtn);
            await Task.Delay(120);
            PumpFrames(root);

            Assert.Equal("482913", copied);
            var otpMsg = await store.GetMessageAsync("demo_m_otp");
            Assert.NotNull(otpMsg);
            Assert.Contains("trash", otpMsg!.Labels, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual("demo_t_otp", host.State.SelectedThreadId);
        }
        finally
        {
            DesktopClipboard.CopyHandlerOverride = null;
        }
    }

    [Fact]
    public async Task Topbar_WrapsCleanlyAt1280px_WithoutClippingRightButtons()
    {
        string cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Mailien.Desktop", "Styles", "mailien-awaui.css"));
        string css = File.ReadAllText(cssPath)
            .Replace("@import \"tailwindcss\";", string.Empty, StringComparison.Ordinal);

        var plat = new HeadlessPlatform();
        var disp = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = disp;
        var textEngine = new DefaultTextEngine(new FontCollection(), new OpenTypeShaper());
        var win = plat.CreateWindow(new WindowOptions { Size = new Size(1280f, 800f) });
        using var uiHost = new UIHost(win, new SoftwareRenderBackend(), textEngine, disp);
        uiHost.AddStyleSheet(css, "mailien-awaui.css");

        var services = new ServiceCollection();
        _ = services.AddMailienUiServices();
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false));
        Assert.True(host.State.SwitchStarterPack("auto-label-inbox"));

        uiHost.Mount(Context.Provide(host, new MailienShell()));
        await Task.Delay(120);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();

        var topbar = WalkAll(uiHost.Root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-topbar", StringComparison.Ordinal));
        var topbarButtons = Walk(topbar)
            .Where(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(topbarButtons);
        foreach (var btn in topbarButtons)
        {
            var rect = btn.BoundingRect;
            float rightEdge = rect.X + rect.Width;
            Assert.True(rightEdge <= 1281f,
                $"Topbar button '{(btn.TextContent ?? string.Empty).Trim()}' overflowed right edge: X={rect.X}, W={rect.Width}, Right={rightEdge}");
        }
    }

    static byte[] CreateSolidPngBytes(int width, int height)
    {
        static uint Crc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in data)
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
            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            byte[] crcBuf = new byte[typeBytes.Length + data.Length];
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

        byte[] raw = new byte[height * (1 + (width * 4))];
        for (int y = 0; y < height; y++)
        {
            int row = y * (1 + (width * 4));
            raw[row] = 0; // filter None
            for (int x = 0; x < width; x++)
            {
                int p = row + 1 + (x * 4);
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

    [Fact]
    public async Task SculptorDrawer_PreservesDraftAcrossRefresh_BlocksLeakedKeymaps_AndSupportsCloseAndUndoClose()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        int initialInboxCount = (await host.Data.QueryThreadsAsync("in:inbox")).Count;
        host.State.ToggleSculptor(true);
        PumpFrames(root);

        var drawer = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-drawer", StringComparison.Ordinal));
        var promptArea = Walk(drawer).OfType<InputElement>().First();

        // Enter text containing single-letter mail shortcuts (e, c, s, u, j, k).
        const string draftText = "Create a TweetDeck swim lane view so each label has its own column";
        ReplaceInputText(root, promptArea, draftText);

        // Dispatch keydown events while textarea is focused; none should trigger mail shortcuts.
        foreach (string? ch in new[] { "e", "c", "s", "u", "j", "k" })
        {
            var rawKey = new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Unknown, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(10), ch);
            root.Input.DispatchKey(in rawKey, null);
        }
        PumpFrames(root);

        Assert.False(host.State.IsComposeOpen);
        Assert.Equal(initialInboxCount, (await host.Data.QueryThreadsAsync("in:inbox")).Count);

        // Trigger a status toast banner insertion + data refresh above the drawer; draft must NOT be lost!
        host.State.Notify("Background sync completed");
        host.State.RaiseDataChanged();
        await Task.Delay(50);
        PumpFrames(root);

        drawer = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-drawer", StringComparison.Ordinal));
        promptArea = Walk(drawer).OfType<InputElement>().First();
        Assert.Equal(draftText, promptArea.Value);
        Assert.Equal(draftText, host.State.SculptorDraftPrompt);

        // Header × Close button must exist and close the drawer cleanly.
        var closeBtn = Walk(drawer)
            .FirstOrDefault(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                                 && (e.TextContent ?? string.Empty).Contains("× Close", StringComparison.Ordinal));
        Assert.NotNull(closeBtn);
        _ = root.Input.DispatchClick(closeBtn!);
        PumpFrames(root);
        Assert.False(host.State.IsSculptorOpen);

        // Reopening restores the draft text.
        host.State.ToggleSculptor(true);
        PumpFrames(root);
        drawer = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-drawer", StringComparison.Ordinal));
        promptArea = Walk(drawer).OfType<InputElement>().First();
        Assert.Equal(draftText, promptArea.Value);

        // Apply a spec change, then click "Undo & Close" to revert the spec AND close the panel.
        string editedYaml = host.State.ActiveSpecYaml.Replace("name: Classic Omamail", "name: Temp Sculpt", StringComparison.Ordinal);
        Assert.True(host.State.ApplySpecYaml(editedYaml, "Temp sculpt", source: "ai-sculptor").IsValid);
        PumpFrames(root);
        Assert.Equal("Temp Sculpt", host.State.ActiveSpec.Metadata.Name);

        var undoCloseBtn = Walk(drawer)
            .FirstOrDefault(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                                 && string.Equals((e.TextContent ?? string.Empty).Trim(), "Undo & Close", StringComparison.Ordinal));
        Assert.NotNull(undoCloseBtn);
        Assert.False(undoCloseBtn!.IsDisabled);
        _ = root.Input.DispatchClick(undoCloseBtn);
        PumpFrames(root);

        Assert.Equal("Classic Omamail", host.State.ActiveSpec.Metadata.Name);
        Assert.False(host.State.IsSculptorOpen);

        // Escape closes the drawer even while the textarea has focus.
        host.State.ToggleSculptor(true);
        PumpFrames(root);
        drawer = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-drawer", StringComparison.Ordinal));
        promptArea = Walk(drawer).OfType<InputElement>().First();
        _ = promptArea.Focus();
        var esc = new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(20), "Escape");
        root.Input.DispatchKey(in esc, null);
        PumpFrames(root);
        Assert.False(host.State.IsSculptorOpen);
    }

    [Fact]
    public async Task KanbanBoardView_DynamicLabelSwimlanes_RendersColumnsAndOpensThreadInReader()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        var spec = Specs.WorkspaceSpecCodec.DeserializeYaml(host.State.ActiveSpecYaml);
        spec.Perspectives.Add(new Specs.PerspectiveSpec
        {
            Id = "label-deck",
            Title = "Label Deck",
            Layout = new Specs.LayoutNode
            {
                Type = "split",
                Direction = "horizontal",
                Children =
                [
                    new Specs.LayoutNode
                    {
                        Component = "KanbanBoard",
                        Ratio = 3,
                        Props = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["title"] = "TweetDeck Labels",
                            ["source"] = "labels",
                            ["includeInbox"] = true,
                            ["columnWidth"] = 280
                        }
                    },
                    new Specs.LayoutNode
                    {
                        Component = "ThreadReader",
                        Ratio = 2,
                        Props = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["showLenses"] = true
                        }
                    }
                ]
            }
        });

        string yaml = Specs.WorkspaceSpecCodec.SerializeYaml(spec);
        var validation = host.State.ApplySpecYaml(yaml, "Added TweetDeck label swimlanes", source: "ai-sculptor");
        Assert.True(validation.IsValid);

        // Auto-switched to the newly sculpted perspective!
        Assert.Equal("label-deck", host.State.ActivePerspectiveId);

        await Task.Delay(150);
        PumpFrames(root);

        var workspaceEl = Walk(root.RootElement)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-workspace", StringComparison.Ordinal));
        string text = CollectText(workspaceEl);

        Assert.Contains("TweetDeck Labels", text, StringComparison.Ordinal);
        Assert.Contains("Outages", text, StringComparison.Ordinal);
        Assert.Contains("GitHub", text, StringComparison.Ordinal);
        Assert.Contains("PaperTrail", text, StringComparison.Ordinal);

        var laneCols = Walk(workspaceEl)
            .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-kanban-col", StringComparison.Ordinal)
                        && !(e.ClassName ?? string.Empty).Contains("mln-aw-kanban-col-", StringComparison.Ordinal))
            .ToList();
        Assert.True(laneCols.Count >= 5, $"Expected >= 5 swimlane columns, got {laneCols.Count}");

        // Clicking a card in the GitHub swimlane opens that thread in the adjacent ThreadReader.
        var ghCard = Walk(workspaceEl)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-thread-row", StringComparison.Ordinal)
                        && (e.TextContent ?? string.Empty).Contains("PR #218", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(ghCard);
        await Task.Delay(100);
        PumpFrames(root);

        Assert.Equal("th-gh-1", host.State.SelectedThreadId);
        Assert.Contains("Merged #218", CollectText(workspaceEl), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SculptorDrawer_InitialRender_ShowsConfiguredAiProviderImmediately()
    {
        var (root, host) = MountShell();
        await Task.Delay(50);
        PumpFrames(root);

        Assert.NotNull(host.ConfigurableAi);
        host.ConfigurableAi!.Configure(
            new AiClientConfig(
                Provider: AiProviderKind.Gemini,
                Model: "gemini-2.5-flash",
                BaseUrl: AiProviderDefaults.DefaultBaseUrl(AiProviderKind.Gemini),
                Enabled: true,
                HasApiKey: true),
            "test-api-key");

        // Open Sculptor cleanly with no draft prompt; initial Build() runs before OnMount()
        // and must still display the configured AI provider immediately.
        host.State.ToggleSculptor(true);
        PumpFrames(root);

        var drawer = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-drawer", StringComparison.Ordinal));
        string drawerText = CollectText(drawer);

        Assert.Contains("Google Gemini · gemini-2.5-flash", drawerText, StringComparison.Ordinal);
        Assert.DoesNotContain("Not configured", drawerText, StringComparison.Ordinal);
        Assert.DoesNotContain("Configure AI Client ->", drawerText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackPickerDialog_SavesCurrentWorkspaceAsCustomPack_ReappliesAndDeletesIt()
    {
        var (root, host) = MountShell();
        await Task.Delay(50);
        PumpFrames(root);

        // Start from Auto-Label Inbox and sculpt a TweetDeck perspective (exact user scenario).
        Assert.True(host.State.SwitchStarterPack("auto-label-inbox"));
        var sculpted = Specs.WorkspaceSpecCodec.DeserializeYaml(host.State.ActiveSpecYaml);
        sculpted.Perspectives.Add(new Specs.PerspectiveSpec
        {
            Id = "tweetdeck",
            Title = "TweetDeck",
            Layout = new Specs.LayoutNode
            {
                Component = "KanbanBoard",
                Props = new Dictionary<string, object?>(StringComparer.Ordinal) { ["source"] = "labels" }
            }
        });
        Assert.True(host.State.ApplySpec(sculpted, "Added TweetDeck view", source: "ai-sculptor").IsValid);
        Assert.Equal("tweetdeck", host.State.ActivePerspectiveId);
        PumpFrames(root);

        // Open Sculptor and click "Save as Pack" -> opens PackPickerDialog defaulting to Current view only (TweetDeck).
        host.State.ToggleSculptor(true);
        PumpFrames(root);
        var saveAsPackBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Save as Pack", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(saveAsPackBtn);
        PumpFrames(root);

        Assert.True(host.State.IsPackPickerOpen);
        string dialogText = CollectAllText(root);
        Assert.Contains("Save Current Workspace as Reusable Pack", dialogText, StringComparison.Ordinal);
        Assert.Contains("Will save: 1 view (TweetDeck) · 0 rules · 0 lenses", dialogText, StringComparison.Ordinal);

        var nameInput = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.Placeholder ?? string.Empty).Contains("TweetDeck Labels", StringComparison.Ordinal));
        Assert.Equal("TweetDeck", nameInput.Value);
        Assert.Contains("overflow-hidden", nameInput.ClassName ?? string.Empty, StringComparison.Ordinal);

        var savePackBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Save Pack", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(savePackBtn);
        PumpFrames(root);

        Assert.True(host.State.PackCatalog.TryGet("tweetdeck", out var savedPack));
        Assert.NotNull(savedPack);
        Assert.True(savedPack!.IsCustom);
        Assert.Equal("tweetdeck", host.State.BaseSpec.Metadata.Slug);
        _ = Assert.Single(host.State.BaseSpec.Perspectives);
        Assert.Equal("TweetDeck", host.State.BaseSpec.Perspectives[0].Title);
        Assert.Empty(host.State.BaseSpec.Rules);
        Assert.Contains("Custom", CollectAllText(root), StringComparison.Ordinal);

        // Switch back to Classic Omamail, then delete the custom pack via Delete button.
        Assert.True(host.State.SwitchStarterPack("classic-omamail"));
        host.State.TogglePackPicker(true);
        PumpFrames(root);

        var deleteBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Delete", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(deleteBtn);
        PumpFrames(root);

        Assert.False(host.State.PackCatalog.TryGet("tweetdeck", out _));
    }

    [Fact]
    public async Task ComposeDialog_FromDropdownContactsAutocompleteHtmlPreviewDraftsAndSend_WorkEndToEnd()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        host.State.ToggleCompose(true);
        await Task.Delay(120);
        PumpFrames(root);

        string text = CollectAllText(root);
        Assert.Contains("New Message", text, StringComparison.Ordinal);
        Assert.Contains("From", text, StringComparison.Ordinal);
        Assert.Contains("To", text, StringComparison.Ordinal);
        Assert.Contains("Cc", text, StringComparison.Ordinal);
        Assert.Contains("HTML Source", text, StringComparison.Ordinal);
        Assert.Contains("Live Preview", text, StringComparison.Ordinal);
        Assert.Contains("rob@example.org", text, StringComparison.Ordinal);

        // Type in To box and pick Elena Rostova from contacts autocomplete.
        var toInput = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.Placeholder ?? string.Empty).Contains("Add recipient", StringComparison.Ordinal));
        ReplaceInputText(root, toInput, "elena");
        await Task.Delay(50);
        PumpFrames(root);

        var elenaOption = WalkAll(root)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-contact-option", StringComparison.Ordinal)
                                 && CollectText(e).Contains("elena@northstar.dev", StringComparison.Ordinal));
        Assert.NotNull(elenaOption);
        _ = root.Input.DispatchClick(elenaOption!);
        PumpFrames(root);
        Assert.Contains("Elena Rostova <elena@northstar.dev>", CollectAllText(root), StringComparison.Ordinal);

        // Type in Cc box and pick Marcus Chen from contacts autocomplete.
        var ccInput = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.Placeholder ?? string.Empty).Contains("Add Cc", StringComparison.Ordinal));
        ReplaceInputText(root, ccInput, "marcus");
        await Task.Delay(50);
        PumpFrames(root);

        var marcusOption = WalkAll(root)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-contact-option", StringComparison.Ordinal)
                                 && CollectText(e).Contains("marcus@northstar.dev", StringComparison.Ordinal));
        Assert.NotNull(marcusOption);
        _ = root.Input.DispatchClick(marcusOption!);
        PumpFrames(root);
        Assert.Contains("Marcus Chen <marcus@northstar.dev>", CollectAllText(root), StringComparison.Ordinal);

        // Enter Subject.
        var subjectInput = WalkAll(root)
            .OfType<InputElement>()
            .First(e => string.Equals(e.Placeholder, "Subject", StringComparison.Ordinal));
        ReplaceInputText(root, subjectInput, "HTML Launch Update");

        // Switch to HTML Source mode, enter full HTML document, verify live preview renders it.
        var htmlSourceBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "HTML Source", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(htmlSourceBtn);
        PumpFrames(root);

        var rawEditor = WalkAll(root)
            .OfType<InputElement>()
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-compose-html-src", StringComparison.Ordinal));
        ReplaceInputText(root, rawEditor, "<!DOCTYPE html><html><body><h2>Big Launch</h2><p>Welcome <strong>everyone</strong>!</p></body></html>");
        await Task.Delay(50);
        PumpFrames(root);

        // Click Preview to confirm live HtmlEmailView renders full HTML.
        var previewBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Preview", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(previewBtn);
        PumpFrames(root);

        var previewSurface = Walk(root.Overlay!.Element!)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        Assert.NotNull(previewSurface);
        Assert.Contains("Big Launch", CollectText(previewSurface!), StringComparison.Ordinal);

        // Save Draft and verify it appears in Drafts list.
        var saveDraftBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Save Draft", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(saveDraftBtn);
        await Task.Delay(80);
        PumpFrames(root);

        var drafts = await host.Data.GetDraftsAsync();
        _ = Assert.Single(drafts);
        Assert.Equal("HTML Launch Update", drafts[0].Subject);

        // Send message and verify it lands in Sent with HTML body and deletes the draft.
        var sendBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Send", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(sendBtn);
        await Task.Delay(100);
        PumpFrames(root);

        Assert.False(host.State.IsComposeOpen);
        Assert.Empty(await host.Data.GetDraftsAsync());
        var sentThreads = await host.Data.QueryThreadsAsync("in:sent");
        var sentThread = Assert.Single(sentThreads, t => t.Subject == "HTML Launch Update");
        var sentMsgs = await host.Data.GetThreadMessagesAsync(sentThread.Id);
        var sent = Assert.Single(sentMsgs);
        Assert.Equal("rob@example.org", sent.From.Email);
        Assert.Equal("elena@northstar.dev", sent.To.Single().Email);
        Assert.Equal("marcus@northstar.dev", sent.Cc.Single().Email);
        Assert.True(sent.HasHtmlBody);
        Assert.Contains("Big Launch", sent.SanitizedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreadReader_ReplyAndForwardButtons_OpenPrefilledComposeDialog()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        host.State.SelectThread("th-pd-1");
        await Task.Delay(100);
        PumpFrames(root);

        var replyBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Reply", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(replyBtn);
        await Task.Delay(100);
        PumpFrames(root);

        Assert.True(host.State.IsComposeOpen);
        string dialogText = CollectAllText(root);
        Assert.Contains("alerts@pagerduty.com", dialogText, StringComparison.Ordinal);
        var subjectInput = WalkAll(root)
            .OfType<InputElement>()
            .First(e => string.Equals(e.Placeholder, "Subject", StringComparison.Ordinal));
        Assert.StartsWith("Re:", subjectInput.Value, StringComparison.Ordinal);
        Assert.Contains("OUTAGE", subjectInput.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CalendarPane_SupportsMonthWorkWeekWeekDayAgenda_Dedupe_Visibility_AndCreateEvent()
    {
        var (root, host) = MountShell();
        await Task.Delay(80);
        PumpFrames(root);

        host.State.SetPerspective("calendar");
        await Task.Delay(120);
        PumpFrames(root);

        string WorkspaceText() => CollectText(
            Walk(root.RootElement).First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-workspace", StringComparison.Ordinal)));

        string initial = WorkspaceText();
        Assert.Contains("Deduplicate events", initial, StringComparison.Ordinal);
        Assert.Contains("Calendars", initial, StringComparison.Ordinal);
        Assert.Contains("Personal", initial, StringComparison.Ordinal);
        Assert.Contains("Work", initial, StringComparison.Ordinal);
        Assert.Contains("Work Week", initial, StringComparison.Ordinal);
        Assert.Contains("Agenda", initial, StringComparison.Ordinal);

        // Toggle "Deduplicate events" checkbox on and verify duplicate badge appears & persists.
        var dedupeCheck = WalkAll(root)
            .FirstOrDefault(e => string.Equals(e.GetAttribute("id"), "cal-dedupe-check", StringComparison.Ordinal)
                                 || string.Equals(e.GetAttribute("data-slot"), "checkbox", StringComparison.Ordinal));
        Assert.NotNull(dedupeCheck);
        _ = root.Input.DispatchClick(dedupeCheck!);
        await Task.Delay(80);
        PumpFrames(root);
        Assert.True(await host.Data.GetCalendarDeduplicateAsync());
        Assert.Contains("1 hidden", WorkspaceText(), StringComparison.Ordinal);

        // Switch through Work Week, Week, Day, and Agenda views.
        foreach (var (btnText, expected) in new[]
                 {
                     ("Work Week", "Time"),
                     ("Week", "Day"),
                     ("Day", "Day Details"),
                     ("Agenda", "Weekly Design Sync")
                 })
        {
            var btn = WalkAll(root)
                .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                            && string.Equals((e.TextContent ?? string.Empty).Trim(), btnText, StringComparison.Ordinal));
            _ = root.Input.DispatchClick(btn);
            await Task.Delay(80);
            PumpFrames(root);
            Assert.Contains(expected, WorkspaceText(), StringComparison.Ordinal);
        }

        // Toggle Work calendar hidden and verify Work-only event disappears.
        Assert.Contains("Mailien Spec Architecture Review", WorkspaceText(), StringComparison.Ordinal);
        await host.Data.SetCalendarVisibleAsync("cal-work", false);
        host.State.RaiseDataChanged();
        await Task.Delay(80);
        PumpFrames(root);
        Assert.DoesNotContain("Mailien Spec Architecture Review", WorkspaceText(), StringComparison.Ordinal);

        // Create a new event via "+ New Event" dialog and verify it appears in Agenda.
        var newBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "+ New Event", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(newBtn);
        await Task.Delay(60);
        PumpFrames(root);

        var titleInput = WalkAll(root)
            .OfType<InputElement>()
            .First(e => string.Equals(e.Placeholder, "Event title", StringComparison.Ordinal));
        ReplaceInputText(root, titleInput, "Launch Prep Sync");

        var saveBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Save", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(saveBtn);
        await Task.Delay(120);
        PumpFrames(root);

        Assert.Contains("Launch Prep Sync", WorkspaceText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CalendarPane_EditEventDialog_SelectsExactCalendarAcrossEvents_AndDedupePrefersDefaultCalendar()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();

        var now = DateTimeOffset.Now;
        var todayLocal = DateOnly.FromDateTime(now.DateTime);
        var start1 = new DateTimeOffset(todayLocal.ToDateTime(new TimeOnly(13, 0), DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(todayLocal.ToDateTime(new TimeOnly(13, 0), DateTimeKind.Unspecified)));
        var start2 = start1.AddDays(1);

        await store.UpsertAccountAsync(new AccountRecord(
            "gm_1", "rob@gmail.com", "Rob", "gmail_oauth", null, "rob@gmail.com", true, now, now));
        await store.UpsertCalendarAsync(new CalendarRecord(
            "rob@gmail.com", "gm_1", "rob@gmail.com", "#92e1c0", IsDefault: true, IsReadOnly: false, IsVisible: true));
        await store.UpsertCalendarAsync(new CalendarRecord(
            "danielle@gmail.com", "gm_1", "danielle@gmail.com", "#cd74e6", IsDefault: false, IsReadOnly: false, IsVisible: true));
        await store.UpsertCalendarEventsAsync([
            new CalendarEventRecord("rob@gmail.com::ev::ev1", "rob@gmail.com", "Rob / Dr. Cirillo", start1, start1.AddHours(1), ["rob@gmail.com", "danielle@gmail.com"], Description: "Post Op appointment"),
            new CalendarEventRecord("danielle@gmail.com::ev::ev1", "danielle@gmail.com", "Rob / Dr. Cirillo", start1, start1.AddHours(1), ["rob@gmail.com", "danielle@gmail.com"], Description: "Post Op appointment"),
            new CalendarEventRecord("danielle@gmail.com::ev::ev2", "danielle@gmail.com", "Danielle Dentist", start2, start2.AddHours(1), ["danielle@gmail.com"])
        ]);
        await store.SetSettingAsync(CalendarViewHelper.SettingDeduplicateEvents, "1");

        var syncEngine = new SyncEngine(store, []);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        using var http = new HttpClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, http), new ScamShieldAiAnalyzer(chat));
        var sanitizer = new HtmlEmailSanitizer();
        var lensRuntime = new LensRuntime();
        var options = new DesktopLaunchOptions(Demo: false, Mcp: false, Background: false);
        var localAdapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, sanitizer, lensRuntime, options);

        _ = new HeadlessPlatform();
        var services = new ServiceCollection();
        _ = services.AddMailienUiServices();
        _ = services.AddSingleton<IMailienUiDataAdapter>(localAdapter);
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, options);

        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(Context.Provide(host, new MailienShell()));
        await Task.Delay(100);
        PumpFrames(root);

        host.State.SetPerspective("calendar");
        await Task.Delay(120);
        PumpFrames(root);

        var agendaBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Agenda", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(agendaBtn);
        await Task.Delay(100);
        PumpFrames(root);

        // 1. Open shared event -> dedupe must pick default calendar (rob@gmail.com), and SelectTrigger must display it.
        var cirilloCard = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-cal-agenda-card", StringComparison.Ordinal)
                        && (e.TextContent ?? string.Empty).Contains("Rob / Dr. Cirillo", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(cirilloCard);
        await Task.Delay(80);
        PumpFrames(root);

        var selectTrigger1 = WalkAll(root)
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-slot"), "select-trigger", StringComparison.Ordinal));
        Assert.NotNull(selectTrigger1);
        Assert.Equal("rob@gmail.com (rob@gmail.com)", (selectTrigger1!.TextContent ?? string.Empty).Trim());

        var closeBtn = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                        && string.Equals((e.TextContent ?? string.Empty).Trim(), "Close", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(closeBtn);
        await Task.Delay(60);
        PumpFrames(root);

        // 2. Open Danielle-only event -> SelectTrigger must switch to danielle@gmail.com.
        var dentistCard = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-cal-agenda-card", StringComparison.Ordinal)
                        && (e.TextContent ?? string.Empty).Contains("Danielle Dentist", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(dentistCard);
        await Task.Delay(80);
        PumpFrames(root);

        var selectTrigger2 = WalkAll(root)
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-slot"), "select-trigger", StringComparison.Ordinal));
        Assert.NotNull(selectTrigger2);
        Assert.Equal("danielle@gmail.com (rob@gmail.com)", (selectTrigger2!.TextContent ?? string.Empty).Trim());
    }

    [Fact]
    public async Task EmailComposerView_SubBarsAndKeyboardShortcuts_RenderAndDispatch()
    {
        var (root, host) = MountShell();
        await Task.Delay(80);
        PumpFrames(root);

        EmailComposerView? composer = null;
        root.Mount(Context.Provide(host, new EmailComposerView { OnInstanceReady = c => composer = c }));
        await Task.Delay(80);
        PumpFrames(root);
        Assert.NotNull(composer);

        // Exercise BuildActiveSubBar across every ToolbarSubBar mode (including None)
        foreach (var bar in Enum.GetValues<EmailComposerView.ToolbarSubBar>())
        {
            composer!.ActiveSubBar = bar;
            var node = composer.BuildActiveSubBar();
            Assert.NotNull(node);
            if (bar == EmailComposerView.ToolbarSubBar.None)
                Assert.Empty(node.Children);
            else
                Assert.NotEmpty(node.Children);
        }

        // Exercise HandleComposerKeyDown via AwAUI focus + DispatchKey + PreviewKeyDown capture
        var composerRoot = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-compose-root", StringComparison.Ordinal));
        _ = Walk(composerRoot).OfType<InputElement>().Last().Focus();
        PumpFrames(root);

        KeyEvent? lastEvent = null;
        root.Input.PreviewKeyDown += ev => lastEvent = ev;

        KeyEvent SendKey(PhysicalKey physicalKey, string key, KeyModifiers mods)
        {
            lastEvent = null;
            var raw = new RawKeyEvent(RawKeyEventType.Down, physicalKey, mods, false, 0, TimeSpan.FromMilliseconds(10), key);
            root.Input.DispatchKey(in raw, null);
            PumpFrames(root);
            Assert.NotNull(lastEvent);
            return lastEvent!;
        }

        composer!.ActiveSubBar = EmailComposerView.ToolbarSubBar.None;
        _ = SendKey(PhysicalKey.KeyB, "b", KeyModifiers.None); // non-Ctrl ignored
        Assert.Equal(EmailComposerView.ToolbarSubBar.None, composer.ActiveSubBar);

        Assert.True(SendKey(PhysicalKey.KeyB, "b", KeyModifiers.Control).DefaultPrevented);
        Assert.True(SendKey(PhysicalKey.KeyI, "i", KeyModifiers.Control).DefaultPrevented);
        Assert.True(SendKey(PhysicalKey.KeyU, "u", KeyModifiers.Control).DefaultPrevented);
        Assert.True(SendKey(PhysicalKey.KeyK, "k", KeyModifiers.Control).DefaultPrevented);
        Assert.Equal(EmailComposerView.ToolbarSubBar.Link, composer.ActiveSubBar);
        // Re-focus editor after sub-bar insertion above editor pane in headless root
        composerRoot = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-compose-root", StringComparison.Ordinal));
        _ = Walk(composerRoot).OfType<InputElement>().Last().Focus();
        PumpFrames(root);
        Assert.True(SendKey(PhysicalKey.KeyK, "k", KeyModifiers.Meta).DefaultPrevented);
        Assert.Equal(EmailComposerView.ToolbarSubBar.None, composer.ActiveSubBar);
        composerRoot = WalkAll(root)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-compose-root", StringComparison.Ordinal));
        _ = Walk(composerRoot).OfType<InputElement>().Last().Focus();
        PumpFrames(root);
        Assert.False(SendKey(PhysicalKey.KeyX, "x", KeyModifiers.Control).DefaultPrevented);

        Assert.True(SendKey(PhysicalKey.KeyS, "s", KeyModifiers.Control).DefaultPrevented);
        Assert.True(SendKey(PhysicalKey.Enter, "Enter", KeyModifiers.Control).DefaultPrevented);
        await Task.Delay(50);
        PumpFrames(root);
    }

    [Fact]
    public async Task ThreadReaderView_TrashButton_ClearsDeletedBodyAndAdvancesToNextThread()
    {
        var (root, host) = MountShell();
        await Task.Delay(120);
        PumpFrames(root);

        var initialThreads = await host.Data.QueryThreadsAsync("in:inbox");
        Assert.True(initialThreads.Count >= 2);

        string firstThreadId = initialThreads[0].Id;
        string secondThreadId = initialThreads[1].Id;
        host.State.SelectThread(firstThreadId);
        await Task.Delay(100);
        PumpFrames(root);

        var firstMsgs = await host.Data.GetThreadMessagesAsync(firstThreadId);
        Assert.NotEmpty(firstMsgs);
        string firstSubject = firstMsgs[^1].Subject;

        var trashButton = Walk(root.RootElement)
            .FirstOrDefault(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                && !(e.ClassName ?? string.Empty).Contains("mln-aw-scope-item", StringComparison.Ordinal)
                && string.Equals((e.TextContent ?? string.Empty).Trim(), "Trash", StringComparison.Ordinal));
        Assert.NotNull(trashButton);

        _ = root.Input.DispatchClick(trashButton);
        await Task.Delay(120);
        PumpFrames(root);

        Assert.Equal(secondThreadId, host.State.SelectedThreadId);
        var readerSubject = Walk(root.RootElement)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-reader-subject", StringComparison.Ordinal));
        Assert.NotNull(readerSubject);
        Assert.DoesNotContain(firstSubject, readerSubject.TextContent ?? string.Empty, StringComparison.Ordinal);

        // Trash every remaining inbox thread and verify the reader clears to the empty state.
        int safety = initialThreads.Count + 2;
        while (host.State.SelectedThreadId is not null && safety-- > 0)
        {
            var nextTrashButton = Walk(root.RootElement)
                .FirstOrDefault(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                    && !(e.ClassName ?? string.Empty).Contains("mln-aw-scope-item", StringComparison.Ordinal)
                    && string.Equals((e.TextContent ?? string.Empty).Trim(), "Trash", StringComparison.Ordinal));
            Assert.NotNull(nextTrashButton);
            _ = root.Input.DispatchClick(nextTrashButton);
            await Task.Delay(100);
            PumpFrames(root);
        }

        Assert.Null(host.State.SelectedThreadId);
        string finalText = CollectText(root.RootElement);
        Assert.Contains("Select a conversation to read.", finalText, StringComparison.Ordinal);
        Assert.Null(Walk(root.RootElement)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-reader-subject", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task KeymapService_TrashAction_ClearsDeletedSelectionAndReaderBody()
    {
        var (root, host) = MountShell();
        await Task.Delay(120);
        PumpFrames(root);

        var initialThreads = await host.Data.QueryThreadsAsync("in:inbox");
        Assert.True(initialThreads.Count >= 2);

        string targetThreadId = initialThreads[0].Id;
        string expectedNextId = initialThreads[1].Id;
        host.State.SelectThread(targetThreadId);
        await Task.Delay(100);
        PumpFrames(root);

        bool executed = await host.Keymaps.ExecuteActionsAsync(["trash"]);
        Assert.True(executed);
        await Task.Delay(120);
        PumpFrames(root);

        Assert.Equal(expectedNextId, host.State.SelectedThreadId);
        Assert.NotEqual(targetThreadId, host.State.SelectedThreadId);
    }

    static string LoadMailienAwAuiCss()
    {
        string cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Mailien.Desktop", "Styles", "mailien-awaui.css"));
        Assert.True(File.Exists(cssPath), $"Missing stylesheet: {cssPath}");
        return File.ReadAllText(cssPath)
            .Replace("@import \"tailwindcss\";", string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void FastWheelScrolling_ScalesWheelAndTouchpadAndDisablesSmoothScrollingOnSoftwareBackend()
    {
        DesktopScrollHelper.ResetTouchpadGestureState();
        Assert.Equal(DesktopScrollHelper.TouchpadMultiplier, DesktopScrollHelper.ComputeScale(isPrecise: true, rawSpeedUnitsPerSecond: 50.0, isWayland: false), precision: 4);
        Assert.Equal(DesktopScrollHelper.WaylandTouchpadMultiplier, DesktopScrollHelper.ComputeScale(isPrecise: true, rawSpeedUnitsPerSecond: 50.0, isWayland: true), precision: 4);
        Assert.Equal(DesktopScrollHelper.WheelMultiplier, DesktopScrollHelper.ComputeScale(isPrecise: false, rawSpeedUnitsPerSecond: 900.0, isWayland: true), precision: 4);

        double fastNonWayland = DesktopScrollHelper.ComputeScale(isPrecise: true, rawSpeedUnitsPerSecond: 1000.0, isWayland: false);
        double fastWayland = DesktopScrollHelper.ComputeScale(isPrecise: true, rawSpeedUnitsPerSecond: 1000.0, isWayland: true);
        Assert.Equal(DesktopScrollHelper.TouchpadMultiplier * DesktopScrollHelper.TouchpadMaxAccelBoost, fastNonWayland, precision: 4);
        Assert.Equal(DesktopScrollHelper.WaylandTouchpadMultiplier * DesktopScrollHelper.TouchpadMaxAccelBoost, fastWayland, precision: 4);

        string css = LoadMailienAwAuiCss();
        var plat = new HeadlessPlatform();
        var disp = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = disp;
        var textEngine = new DefaultTextEngine(new FontCollection(), new OpenTypeShaper());
        var win = plat.CreateWindow(new WindowOptions { Size = new Size(800f, 500f) });
        using var uiHost = new UIHost(win, new SoftwareRenderBackend(), textEngine, disp);
        uiHost.AddStyleSheet(css, "mailien-awaui.css");

        var sc = new ScrollController();
        var paragraphs = Enumerable.Range(1, 200)
            .Select(i => (Node)new Paragraph { Class = "mln-aw-html-p", Children = [with([new Text($"Scrollable line {i}")])] })
            .ToArray();
        var paneBody = UiHelpers.ScrollBox("mln-aw-pane-body", paragraphs);
        paneBody.ScrollController = sc;
        var pane = new Div
        {
            Class = "mln-aw-pane",
            Style = "width:800px;height:500px;",
            Children = [with([paneBody])]
        };

        DesktopScrollHelper.ConfigurePipeline(uiHost.Root);
        var pipeline = Assert.IsType<RenderPipeline>(uiHost.Root.Pipeline);
        Assert.False(pipeline.SmoothScrolling);
        Assert.False(pipeline.InterpolatePreciseWheel);
        Assert.Equal(ScrollAnimation.Instant, pipeline.WheelAnimation);
        Assert.Equal(ScrollAnimation.Instant, pipeline.PreciseWheelAnimation);

        uiHost.Mount(pane);
        for (int i = 0; i < 4; i++)
            uiHost.RunFrame();

        Assert.True(sc.MaxOffset.Y > 1000);
        var target = uiHost.Root.RootElement.Children[0].Children[0].Children[0];
        double baseTouchpad = DesktopScrollHelper.EffectiveTouchpadBaseMultiplier;

        // 1. Discrete mouse wheel notch (100px raw delta -> 180px immediate jump in 1 frame).
        var mouseWheel = new RawPointerEvent(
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
            -100f,
            false);
        uiHost.Root.Input.DispatchPointer(in mouseWheel, target);
        uiHost.RunFrame();
        Assert.Equal(180.0, sc.OffsetY, precision: 1);

        // 2. Isolated precise touchpad delta uses the effective base multiplier.
        var touchpadWheel = new RawPointerEvent(
            RawPointerEventType.Wheel,
            PointerType.Mouse,
            1L,
            new Point(300f, 250f),
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(40),
            0f,
            0f,
            -10f,
            true);
        uiHost.Root.Input.DispatchPointer(in touchpadWheel, target);
        uiHost.RunFrame();
        Assert.Equal(180.0 + (10.0 * baseTouchpad), sc.OffsetY, precision: 1);

        // 3. Rapid sequence of small touchpad deltas accelerates beyond base multiplier.
        DesktopScrollHelper.ResetTouchpadGestureState();
        double beforeBurst = sc.OffsetY;
        for (int i = 0; i < 6; i++)
        {
            var burst = new RawPointerEvent(
                RawPointerEventType.Wheel,
                PointerType.Mouse,
                1L,
                new Point(300f, 250f),
                PointerButtons.None,
                PointerButtons.None,
                KeyModifiers.None,
                TimeSpan.FromMilliseconds(100 + (i * 10)),
                0f,
                0f,
                -5f,
                true);
            uiHost.Root.Input.DispatchPointer(in burst, target);
            uiHost.RunFrame();
        }
        double burstDistance = sc.OffsetY - beforeBurst;
        double unacceleratedDistance = 6 * 5.0 * baseTouchpad;
        Assert.True(burstDistance > unacceleratedDistance, $"Expected accelerated burst {burstDistance} > {unacceleratedDistance}");

        // 4. Direction reversal and long pause reset acceleration back to base scale.
        double beforeReverse = sc.OffsetY;
        var reverseWheel = new RawPointerEvent(
            RawPointerEventType.Wheel,
            PointerType.Mouse,
            1L,
            new Point(300f, 250f),
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(160),
            0f,
            0f,
            10f,
            true);
        uiHost.Root.Input.DispatchPointer(in reverseWheel, target);
        uiHost.RunFrame();
        Assert.Equal(beforeReverse - (10.0 * baseTouchpad), sc.OffsetY, precision: 1);

        double beforeAfterPause = sc.OffsetY;
        var afterPause = new RawPointerEvent(
            RawPointerEventType.Wheel,
            PointerType.Mouse,
            1L,
            new Point(300f, 250f),
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(400),
            0f,
            0f,
            -10f,
            true);
        uiHost.Root.Input.DispatchPointer(in afterPause, target);
        uiHost.RunFrame();
        Assert.Equal(beforeAfterPause + (10.0 * baseTouchpad), sc.OffsetY, precision: 1);
    }

    [Fact]
    public async Task PageUpAndPageDown_ScrollActiveScrollablePane_AndOpenDialog_WithoutStealingSingleLineInput()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await store.UpsertAccountAsync(new AccountRecord("acc-1", "rob@example.com", "Rob", "demo", null, "rob@example.com", true, now, now));

        var msgs = new List<MessageRecord>();
        for (int i = 0; i < 40; i++)
        {
            string body = i == 0
                ? string.Join("\n\n", Enumerable.Range(1, 80).Select(n => $"Paragraph {n}: Long message body line for scrolling."))
                : $"Message body {i}";
            msgs.Add(new MessageRecord(
                $"msg-{i}", "acc-1", $"thr-{i}",
                new EmailAddress($"Sender {i}", $"s{i}@example.com"),
                [new EmailAddress("Rob", "rob@example.com")],
                [],
                $"Subject {i}",
                $"Snippet {i}",
                body,
                now.AddMinutes(-i),
                IsRead: false,
                IsStarred: false,
                HasListUnsubscribe: false,
                AuthResults: string.Empty,
                Labels: ["inbox"],
                Attachments: [],
                LinkHosts: []));
        }
        await store.UpsertMessagesAsync(msgs);

        var syncEngine = new SyncEngine(store, []);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        using var http = new HttpClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, http), new ScamShieldAiAnalyzer(chat));
        var adapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, new HtmlEmailSanitizer(), new LensRuntime(), new DesktopLaunchOptions(Demo: false, Mcp: false, Background: false));

        string css = LoadMailienAwAuiCss();
        var plat = new HeadlessPlatform();
        var services = new ServiceCollection();
        _ = services.AddMailienUiServices();
        _ = services.AddSingleton<IMailienUiDataAdapter>(adapter);
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, new DesktopLaunchOptions(Demo: false, Mcp: false, Background: false));
        var disp = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = disp;
        var textEngine = new DefaultTextEngine(new FontCollection(), new OpenTypeShaper());
        var win = plat.CreateWindow(new WindowOptions { Size = new Size(1280f, 600f) });
        using var uiHost = new UIHost(win, new SoftwareRenderBackend(), textEngine, disp);
        uiHost.AddStyleSheet(css, "mailien-awaui.css");
        uiHost.Mount(Context.Provide(host, new MailienShell()));

        await Task.Delay(150);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();

        var scrollablePanes = Walk(uiHost.Root.RootElement)
            .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-pane-body", StringComparison.Ordinal))
            .ToList();
        Assert.True(scrollablePanes.Count >= 3);

        var threadListPane = scrollablePanes[1];
        var readerPane = scrollablePanes[2];
        Assert.True(threadListPane.ScrollController.MaxOffset.Y > 200);
        Assert.True(readerPane.ScrollController.MaxOffset.Y > 200);

        void PressKey(PhysicalKey pk, string key)
        {
            var raw = new RawKeyEvent(RawKeyEventType.Down, pk, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(10), key);
            uiHost.Root.Input.DispatchKey(in raw, null);
            uiHost.RunFrame();
        }

        // 1. Clicking inside thread list focuses it and PageDown/PageUp scroll it.
        Assert.True(threadListPane.Focus());
        uiHost.RunFrame();
        PressKey(PhysicalKey.PageDown, "PageDown");
        Assert.True(threadListPane.ScrollController.OffsetY > 100);
        double afterDown = threadListPane.ScrollController.OffsetY;
        PressKey(PhysicalKey.PageUp, "PageUp");
        Assert.True(threadListPane.ScrollController.OffsetY < afterDown);

        // 2. Hovering reader pane and pressing PageDown scrolls the hovered reader pane.
        var readerCenter = readerPane.BoundingRect;
        var move = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            1L,
            new Point(readerCenter.X + 40f, readerCenter.Y + 40f),
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20),
            0f,
            0f,
            0f,
            false);
        uiHost.Root.Input.DispatchPointer(in move, readerPane);
        uiHost.RunFrame();
        PressKey(PhysicalKey.PageDown, "PageDown");
        Assert.True(readerPane.ScrollController.OffsetY > 100);

        // 3. Focusing single-line topbar search input must NOT hijack PageDown.
        var searchInput = Walk(uiHost.Root.RootElement)
            .OfType<InputElement>()
            .First(e => (e.Placeholder ?? string.Empty).Contains("Search mail", StringComparison.Ordinal));
        Assert.True(searchInput.Focus());
        uiHost.RunFrame();
        double readerBeforeSearchKey = readerPane.ScrollController.OffsetY;
        PressKey(PhysicalKey.PageDown, "PageDown");
        Assert.Equal(readerBeforeSearchKey, readerPane.ScrollController.OffsetY, precision: 2);

        // 4. Opening Settings -> Accounts (in OverlayRoot) and pressing PageDown scrolls the dialog, not workspace behind it.
        host.State.OpenSettings("accounts");
        await Task.Delay(120);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();

        var dialogScroll = WalkAll(uiHost.Root)
            .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-dialog-scroll", StringComparison.Ordinal)
                                 && e.ScrollController.MaxOffset.Y > 20);
        Assert.NotNull(dialogScroll);
        Assert.True(dialogScroll!.Focus());
        uiHost.RunFrame();
        double readerBeforeDialogKey = readerPane.ScrollController.OffsetY;
        PressKey(PhysicalKey.PageDown, "PageDown");
        Assert.True(dialogScroll.ScrollController.OffsetY > 0);
        Assert.Equal(readerBeforeDialogKey, readerPane.ScrollController.OffsetY, precision: 2);
    }

    [Fact]
    public async Task DeletingMultiMessageLargeHtmlThread_InPopulatedLocalDb_CompletesQuicklyAndUpdatesSelection()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await store.UpsertAccountAsync(new AccountRecord("acc-1", "rob@example.com", "Rob", "demo", null, "rob@example.com", true, now, now));

        string largeHtml = "<div>" + string.Join("", Enumerable.Range(1, 2000).Select(i => $"<p>Large newsletter block {i} with repeated details.</p>")) + "</div>";
        Assert.True(largeHtml.Length > 100_000);

        var msgs = new List<MessageRecord>();
        for (int i = 0; i < 150; i++)
        {
            if (i == 0)
            {
                msgs.Add(new MessageRecord(
                    "big-m1", "acc-1", "thr-big",
                    new EmailAddress("Big Newsletter", "news@example.com"),
                    [new EmailAddress("Rob", "rob@example.com")],
                    [],
                    "Huge Multi-Message Thread",
                    "Snippet big 1",
                    "Plain text big 1",
                    now.AddMinutes(-1),
                    IsRead: false,
                    IsStarred: false,
                    HasListUnsubscribe: true,
                    AuthResults: string.Empty,
                    Labels: ["inbox"],
                    Attachments: [],
                    LinkHosts: [],
                    BodyHtml: largeHtml));
                msgs.Add(new MessageRecord(
                    "big-m2", "acc-1", "thr-big",
                    new EmailAddress("Big Newsletter", "news@example.com"),
                    [new EmailAddress("Rob", "rob@example.com")],
                    [],
                    "Re: Huge Multi-Message Thread",
                    "Snippet big 2",
                    "Plain text big 2",
                    now,
                    IsRead: false,
                    IsStarred: false,
                    HasListUnsubscribe: true,
                    AuthResults: string.Empty,
                    Labels: ["inbox"],
                    Attachments: [],
                    LinkHosts: [],
                    BodyHtml: largeHtml));
            }
            else
            {
                msgs.Add(new MessageRecord(
                    $"msg-{i}", "acc-1", $"thr-{i}",
                    new EmailAddress($"Sender {i}", $"s{i}@example.com"),
                    [new EmailAddress("Rob", "rob@example.com")],
                    [],
                    $"Subject {i}",
                    $"Snippet {i}",
                    $"Body {i}",
                    now.AddMinutes(-(i + 2)),
                    IsRead: false,
                    IsStarred: false,
                    HasListUnsubscribe: false,
                    AuthResults: string.Empty,
                    Labels: ["inbox"],
                    Attachments: [],
                    LinkHosts: []));
            }
        }
        await store.UpsertMessagesAsync(msgs);

        var syncEngine = new SyncEngine(store, []);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        using var http = new HttpClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, http), new ScamShieldAiAnalyzer(chat));
        var options = new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false);
        var adapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, new HtmlEmailSanitizer(), new LensRuntime(), options);

        _ = new HeadlessPlatform();
        var services = new ServiceCollection();
        _ = services.AddMailienUiServices();
        _ = services.AddSingleton<IMailienUiDataAdapter>(adapter);
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, options);

        var dispatcher = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = dispatcher;
        var root = new UIRoot(dispatcher);
        root.Mount(Context.Provide(host, new MailienShell()));
        await Task.Delay(150);
        PumpFrames(root);

        Assert.Equal("thr-big", host.State.SelectedThreadId);

        var trashButton = Walk(root.RootElement)
            .FirstOrDefault(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                && !(e.ClassName ?? string.Empty).Contains("mln-aw-scope-item", StringComparison.Ordinal)
                && string.Equals((e.TextContent ?? string.Empty).Trim(), "Trash", StringComparison.Ordinal));
        Assert.NotNull(trashButton);

        _ = root.Input.DispatchClick(trashButton);
        await Task.Delay(200);
        PumpFrames(root);

        Assert.Equal("thr-1", host.State.SelectedThreadId);

        var pending = await store.GetPendingOutboxOpsAsync("acc-1");
        var op = Assert.Single(pending);
        Assert.DoesNotContain("Large newsletter block", op.PayloadJson, StringComparison.Ordinal);

        long ftsCount = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM messages_fts;";
            return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
        });
        Assert.Equal(151L, ftsCount);
    }

    [Fact]
    public async Task JKNavigation_WorksFromUnfocusedStartupAndEmailBody_AndKeepsCenterListHighlightedAndScrolledIntoView()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await store.UpsertAccountAsync(new AccountRecord("acc-1", "rob@example.com", "Rob", "demo", null, "rob@example.com", true, now, now));

        var msgs = new List<MessageRecord>();
        for (int i = 0; i < 25; i++)
        {
            string body = string.Join("\n\n", Enumerable.Range(1, 40).Select(n => $"Message {i} paragraph {n} long enough to scroll."));
            msgs.Add(new MessageRecord(
                $"msg-{i}", "acc-1", $"thr-{i}",
                new EmailAddress($"Sender {i}", $"s{i}@example.com"),
                [new EmailAddress("Rob", "rob@example.com")],
                [],
                $"Subject {i}",
                $"Snippet {i}",
                body,
                now.AddMinutes(-i),
                IsRead: false,
                IsStarred: false,
                HasListUnsubscribe: false,
                AuthResults: string.Empty,
                Labels: ["inbox"],
                Attachments: [],
                LinkHosts: []));
        }
        await store.UpsertMessagesAsync(msgs);

        var syncEngine = new SyncEngine(store, []);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        using var http = new HttpClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, http), new ScamShieldAiAnalyzer(chat));
        var options = new DesktopLaunchOptions(Demo: false, Mcp: false, Background: false);
        var adapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, new HtmlEmailSanitizer(), new LensRuntime(), options);

        string css = LoadMailienAwAuiCss();
        var plat = new HeadlessPlatform();
        var services = new ServiceCollection();
        _ = services.AddMailienUiServices();
        _ = services.AddSingleton<IMailienUiDataAdapter>(adapter);
        var provider = services.BuildServiceProvider();
        var host = new MailienAwAuiHost(provider, options);

        var disp = new ImmediateDispatcher();
        Reactive.DefaultDispatcher = disp;
        var textEngine = new DefaultTextEngine(new FontCollection(), new OpenTypeShaper());
        var win = plat.CreateWindow(new WindowOptions { Size = new Size(1280f, 600f) });
        using var uiHost = new UIHost(win, new SoftwareRenderBackend(), textEngine, disp);
        uiHost.AddStyleSheet(css, "mailien-awaui.css");
        uiHost.Mount(Context.Provide(host, new MailienShell()));

        await Task.Delay(150);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();

        void PressKey(PhysicalKey pk, string key)
        {
            var raw = new RawKeyEvent(RawKeyEventType.Down, pk, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(10), key);
            uiHost.Root.Input.DispatchKey(in raw, null);
            for (int i = 0; i < 4; i++)
                uiHost.RunFrame();
        }

        List<Element> GetPaneBodies() =>
            [.. Walk(uiHost.Root.RootElement).Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-pane-body", StringComparison.Ordinal))];

        void AssertSelectedRowHighlightedAndVisible(string expectedThreadId, string expectedSubject)
        {
            Assert.Equal(expectedThreadId, host.State.SelectedThreadId);
            var panes = GetPaneBodies();
            var listPane = panes[1];
            var selectedRows = Walk(listPane)
                .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-thread-row", StringComparison.Ordinal)
                    && (e.ClassName ?? string.Empty).Contains("selected", StringComparison.Ordinal))
                .ToList();
            var row = Assert.Single(selectedRows);
            Assert.Equal(expectedThreadId, row.GetAttribute("data-thread-id"));

            var listRect = listPane.BoundingRect;
            var rowRect = row.BoundingRect;
            Assert.True(rowRect.Y >= listRect.Y - 1.0f, $"Row top {rowRect.Y} above list top {listRect.Y} for {expectedThreadId}");
            Assert.True(rowRect.Y + rowRect.Height <= listRect.Y + listRect.Height + 1.0f, $"Row bottom {rowRect.Y + rowRect.Height} below list bottom {listRect.Y + listRect.Height} for {expectedThreadId}");

            var readerSubject = Walk(uiHost.Root.RootElement)
                .FirstOrDefault(e => (e.ClassName ?? string.Empty).Contains("mln-aw-reader-subject", StringComparison.Ordinal));
            Assert.NotNull(readerSubject);
            Assert.Equal(expectedSubject, (readerSubject!.TextContent ?? string.Empty).Trim());
        }

        // 1. Pressing j immediately after mount (unfocused) works and highlights thr-1.
        Assert.Null(uiHost.Root.FocusManager.FocusedElement);
        Assert.Equal("thr-0", host.State.SelectedThreadId);
        PressKey(PhysicalKey.KeyJ, "j");
        await Task.Delay(80);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();
        AssertSelectedRowHighlightedAndVisible("thr-1", "Subject 1");

        // 2. Click inside the email body, scroll reader down, then navigate repeatedly with j/k.
        var bodyEl = Walk(uiHost.Root.RootElement)
            .First(e => (e.ClassName ?? string.Empty).Contains("mln-aw-message-body", StringComparison.Ordinal)
                || (e.ClassName ?? string.Empty).Contains("mln-aw-html-surface", StringComparison.Ordinal));
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1L, new Point(800f, 300f), PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(20), 1f, 0f, 0f, false);
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1L, new Point(800f, 300f), PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(30), 0f, 0f, 0f, false);
        uiHost.Root.Input.DispatchPointer(in down, bodyEl);
        uiHost.Root.Input.DispatchPointer(in up, bodyEl);
        uiHost.RunFrame();
        Assert.NotNull(uiHost.Root.FocusManager.FocusedElement);

        var readerPane = GetPaneBodies()[2];
        readerPane.ScrollController.JumpTo(0, 220);
        uiHost.RunFrame();
        Assert.True(readerPane.ScrollController.OffsetY > 100);

        PressKey(PhysicalKey.KeyJ, "j");
        await Task.Delay(80);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();
        Assert.NotNull(uiHost.Root.FocusManager.FocusedElement);
        Assert.Equal(0.0, GetPaneBodies()[2].ScrollController.OffsetY, precision: 1);
        AssertSelectedRowHighlightedAndVisible("thr-2", "Subject 2");

        // 3. Navigate past viewport down to thr-12 and verify list scrolls and highlights thr-12.
        for (int step = 3; step <= 12; step++)
            PressKey(PhysicalKey.KeyJ, "j");
        await Task.Delay(120);
        for (int i = 0; i < 8; i++)
            uiHost.RunFrame();
        Assert.True(GetPaneBodies()[1].ScrollController.OffsetY > 0);
        AssertSelectedRowHighlightedAndVisible("thr-12", "Subject 12");

        // 4. Navigate back up to thr-0 and verify list scrolls back up.
        for (int step = 11; step >= 0; step--)
            PressKey(PhysicalKey.KeyK, "k");
        await Task.Delay(120);
        for (int i = 0; i < 8; i++)
            uiHost.RunFrame();
        AssertSelectedRowHighlightedAndVisible("thr-0", "Subject 0");

        // 5. Clicking a button inside the reader (Star) and pressing j still works.
        var starBtn = Walk(uiHost.Root.RootElement)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                && string.Equals((e.TextContent ?? string.Empty).Trim(), "Star", StringComparison.Ordinal));
        _ = uiHost.Root.Input.DispatchClick(starBtn);
        await Task.Delay(80);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();
        PressKey(PhysicalKey.KeyJ, "j");
        await Task.Delay(80);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();
        AssertSelectedRowHighlightedAndVisible("thr-1", "Subject 1");

        // 6. Opening a ContextMenu blocks j while the popup is open.
        var trigger = WalkAll(uiHost.Root)
            .First(e => string.Equals(e.GetAttribute("data-slot"), "context-menu-trigger", StringComparison.Ordinal));
        var rDown = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1L, new Point(300f, 160f), PointerButtons.Right, PointerButtons.Right, KeyModifiers.None, TimeSpan.FromMilliseconds(40), 1f, 0f, 0f, false);
        var rUp = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1L, new Point(300f, 160f), PointerButtons.Right, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(50), 0f, 0f, 0f, false);
        uiHost.Root.Input.DispatchPointer(in rDown, trigger);
        uiHost.Root.Input.DispatchPointer(in rUp, trigger);
        for (int i = 0; i < 6; i++)
            uiHost.RunFrame();
        Assert.True(uiHost.Root.IsScrollLockActive || uiHost.Root.IsPointerBlockingActive);

        PressKey(PhysicalKey.KeyJ, "j");
        await Task.Delay(60);
        for (int i = 0; i < 4; i++)
            uiHost.RunFrame();
        Assert.Equal("thr-1", host.State.SelectedThreadId);
    }

    [Fact]
    public async Task JKNavigation_WorksAcrossStarterPacks_AndMatchesActiveListOrder()
    {
        var (root, host) = MountShell();
        await Task.Delay(100);
        PumpFrames(root);

        void PressKey(PhysicalKey pk, string key)
        {
            var raw = new RawKeyEvent(RawKeyEventType.Down, pk, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(10), key);
            root.Input.DispatchKey(in raw, null);
            PumpFrames(root);
        }

        // 1. auto-label-inbox: inbox & unlabeled perspectives
        Assert.True(host.State.SwitchStarterPack("auto-label-inbox"));
        await Task.Delay(100);
        PumpFrames(root);
        string? startInbox = host.State.SelectedThreadId;
        Assert.NotNull(startInbox);
        PressKey(PhysicalKey.KeyJ, "j");
        Assert.NotEqual(startInbox, host.State.SelectedThreadId);

        host.State.SetPerspective("unlabeled");
        await Task.Delay(100);
        PumpFrames(root);
        var unlabeledExpected = await host.Data.QueryThreadsAsync("in:inbox -has:userlabels");
        Assert.NotEmpty(unlabeledExpected);
        host.State.SelectThread(null);
        PumpFrames(root);
        PressKey(PhysicalKey.KeyJ, "j");
        Assert.Equal(unlabeledExpected[0].Id, host.State.SelectedThreadId);
        if (unlabeledExpected.Count >= 2)
        {
            PressKey(PhysicalKey.KeyJ, "j");
            Assert.Equal(unlabeledExpected[1].Id, host.State.SelectedThreadId);
            PressKey(PhysicalKey.KeyK, "k");
            Assert.Equal(unlabeledExpected[0].Id, host.State.SelectedThreadId);
        }
        else
        {
            PressKey(PhysicalKey.KeyJ, "j");
            Assert.Equal(unlabeledExpected[0].Id, host.State.SelectedThreadId);
        }

        // 2. hey-screener: DigestPanel highlights selected row and responds to j/k
        Assert.True(host.State.SwitchStarterPack("hey-screener"));
        host.State.SetPerspective("feed");
        await Task.Delay(100);
        PumpFrames(root);
        var feedThreads = await host.Data.QueryThreadsAsync("has:unsubscribe");
        Assert.NotEmpty(feedThreads);
        host.State.SelectThread(null);
        PumpFrames(root);
        PressKey(PhysicalKey.KeyJ, "j");
        string expectedFeedId = feedThreads[0].Id;
        if (feedThreads.Count >= 2)
        {
            PressKey(PhysicalKey.KeyJ, "j");
            expectedFeedId = feedThreads[1].Id;
        }
        Assert.Equal(expectedFeedId, host.State.SelectedThreadId);
        var selectedFeedRows = Walk(root.RootElement)
            .Where(e => (e.ClassName ?? string.Empty).Contains("mln-aw-thread-row", StringComparison.Ordinal)
                && (e.ClassName ?? string.Empty).Contains("selected", StringComparison.Ordinal))
            .ToList();
        var selectedFeedRow = Assert.Single(selectedFeedRows);
        Assert.Equal(expectedFeedId, selectedFeedRow.GetAttribute("data-thread-id"));

        // 3. dev-triage
        Assert.True(host.State.SwitchStarterPack("dev-triage"));
        await Task.Delay(100);
        PumpFrames(root);
        var triageThreads = await host.Data.QueryThreadsAsync("in:inbox");
        Assert.True(triageThreads.Count >= 2);
        host.State.SelectThread(triageThreads[0].Id);
        PumpFrames(root);
        PressKey(PhysicalKey.KeyJ, "j");
        Assert.Equal(triageThreads[1].Id, host.State.SelectedThreadId);

        // 4. finance-receipts: AnnotationTable
        Assert.True(host.State.SwitchStarterPack("finance-receipts"));
        await Task.Delay(100);
        PumpFrames(root);
        var financeRows = await host.Data.QueryAnnotationsAsync("finance.invoice");
        var financeThreadIds = financeRows.Select(static r => r.ThreadId).Distinct(StringComparer.Ordinal).ToList();
        Assert.True(financeThreadIds.Count >= 2);
        host.State.SelectThread(financeThreadIds[0]);
        PumpFrames(root);
        PressKey(PhysicalKey.KeyJ, "j");
        Assert.Equal(financeThreadIds[1], host.State.SelectedThreadId);
    }

    [Fact]
    public async Task QueryThreadList_MultiSelectCheckboxesRangeAndBulkActions_WorkInDesktopAwAui()
    {
        var (root, host) = MountShell();
        await Task.Delay(120);
        PumpFrames(root);

        var initialThreads = await host.Data.QueryThreadsAsync("in:inbox");
        Assert.True(initialThreads.Count >= 3);
        string id0 = initialThreads[0].Id;
        string id1 = initialThreads[1].Id;
        string id2 = initialThreads[2].Id;

        Element FindCheckboxInWrap(string attrName, string attrValue)
        {
            var wrap = Walk(root.RootElement)
                .First(e => string.Equals(e.GetAttribute(attrName), attrValue, StringComparison.Ordinal));
            return Walk(wrap)
                .First(e => string.Equals(e.GetAttribute("role"), "checkbox", StringComparison.Ordinal)
                    || string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase));
        }

        // 1. Clicking row checkboxes selects rows without altering active reader thread and displays bulk bar.
        Assert.Equal(id0, host.State.SelectedThreadId);
        _ = root.Input.DispatchClick(FindCheckboxInWrap("data-thread-check", id1));
        PumpFrames(root);
        _ = root.Input.DispatchClick(FindCheckboxInWrap("data-thread-check", id2));
        PumpFrames(root);

        Assert.Equal(id0, host.State.SelectedThreadId);
        Assert.Equal(2, host.State.SelectedThreadIds.Count);
        Assert.True(host.State.IsThreadChecked(id1));
        Assert.True(host.State.IsThreadChecked(id2));
        Assert.Contains("2 selected", CollectText(root.RootElement), StringComparison.Ordinal);
        var bulkBar = Walk(root.RootElement)
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-bulk-bar"), "true", StringComparison.Ordinal));
        Assert.NotNull(bulkBar);

        // 2. Bulk "Label…" button opens LabelPromptDialog for both selected threads and applies label to both.
        var labelBtn = Walk(bulkBar!)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                && string.Equals((e.TextContent ?? string.Empty).Trim(), "Label…", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(labelBtn);
        PumpFrames(root);

        Assert.Contains("2 selected threads", CollectAllText(root), StringComparison.Ordinal);
        var vipChip = WalkAll(root)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                && (e.TextContent ?? string.Empty).Contains("VIP", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(vipChip);
        await Task.Delay(80);
        PumpFrames(root);

        var afterLabel = (await host.Data.QueryThreadsAsync("in:inbox")).ToDictionary(static t => t.Id, StringComparer.Ordinal);
        Assert.Contains("VIP", afterLabel[id1].Labels, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("VIP", afterLabel[id2].Labels, StringComparer.OrdinalIgnoreCase);

        // 3. Bulk "Archive" button archives both selected threads and hides the bulk bar.
        bulkBar = Walk(root.RootElement)
            .First(e => string.Equals(e.GetAttribute("data-bulk-bar"), "true", StringComparison.Ordinal));
        var archiveBtn = Walk(bulkBar)
            .First(e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase)
                && string.Equals((e.TextContent ?? string.Empty).Trim(), "Archive", StringComparison.Ordinal));
        _ = root.Input.DispatchClick(archiveBtn);
        await Task.Delay(100);
        PumpFrames(root);

        var afterArchive = await host.Data.QueryThreadsAsync("in:inbox");
        Assert.DoesNotContain(afterArchive, t => t.Id == id1);
        Assert.DoesNotContain(afterArchive, t => t.Id == id2);
        Assert.False(host.State.HasMultiSelection);
        Assert.Null(Walk(root.RootElement)
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-bulk-bar"), "true", StringComparison.Ordinal)));

        // 4. Select-all header checkbox checks all remaining rows; Escape clears selection.
        _ = root.Input.DispatchClick(FindCheckboxInWrap("data-thread-select-all", "true"));
        PumpFrames(root);
        Assert.Equal(afterArchive.Count, host.State.SelectedThreadIds.Count);

        var esc = new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(30), "Escape");
        root.Input.DispatchKey(in esc, null);
        PumpFrames(root);
        Assert.False(host.State.HasMultiSelection);

        // 5. Shift+Click selects a range and Ctrl+Click toggles a single row.
        Assert.True(afterArchive.Count >= 2);
        string rem0 = afterArchive[0].Id;
        string rem1 = afterArchive[1].Id;
        host.State.SelectThread(rem0);
        PumpFrames(root);

        var row1 = Walk(root.RootElement)
            .First(e => string.Equals(e.GetAttribute("data-thread-id"), rem1, StringComparison.Ordinal));
        var shiftDown = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, new Point(10, 10), PointerButtons.Left, PointerButtons.Left, KeyModifiers.Shift, TimeSpan.FromMilliseconds(40), 1f, 0f, 0f, false);
        var shiftUp = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, new Point(10, 10), PointerButtons.Left, PointerButtons.None, KeyModifiers.Shift, TimeSpan.FromMilliseconds(50), 0f, 0f, 0f, false);
        root.Input.DispatchPointer(in shiftDown, row1);
        root.Input.DispatchPointer(in shiftUp, row1);
        PumpFrames(root);

        Assert.True(host.State.IsThreadChecked(rem0));
        Assert.True(host.State.IsThreadChecked(rem1));
    }
}
