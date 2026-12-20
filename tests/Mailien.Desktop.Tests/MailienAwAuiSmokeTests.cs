using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Headless;
using AwAUI.Shadcn;
using AwAUI.Threading;
using AwAUI.UI;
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

        // Open Settings modal and check 4 tabs
        host.State.OpenSettings("ai");
        await Task.Delay(100);
        PumpFrames(root);
        var settingsText = CollectText(root.RootElement);
        Assert.Contains("AI Client", settingsText, StringComparison.Ordinal);
        Assert.Contains("Accounts", settingsText, StringComparison.Ordinal);
        Assert.Contains("Cloud & Sync", settingsText, StringComparison.Ordinal);
        Assert.Contains("Scam & MCP", settingsText, StringComparison.Ordinal);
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
