using Bunit;
using Mailien.UI.Components.Widgets;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class ThreadReaderSecurityTests : BunitContext
{
    public ThreadReaderSecurityTests() => _ = Services.AddMailienUiServices();

    [Fact]
    public void ThreadReaderWidget_UsesStrictSandboxedIframe_WithoutScriptsOrSameOrigin()
    {
        var state = Services.GetRequiredService<WorkspaceStateService>();
        state.SelectThread("th-otp-1");

        var cut = Render<ThreadReaderWidget>();
        var iframe = cut.Find("iframe");

        string? sandbox = iframe.GetAttribute("sandbox");
        Assert.Equal("allow-popups allow-popups-to-escape-sandbox", sandbox);
        Assert.DoesNotContain("allow-scripts", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("allow-same-origin", cut.Markup, StringComparison.OrdinalIgnoreCase);

        string? srcdoc = iframe.GetAttribute("srcdoc");
        Assert.NotNull(srcdoc);
        Assert.Contains("482910", srcdoc, StringComparison.Ordinal);
    }

    [Fact]
    public void ThreadReaderWidget_BlocksRemoteImagesByDefault_AndOpensLensInspector()
    {
        var state = Services.GetRequiredService<WorkspaceStateService>();
        state.SelectThread("th-stripe-1");

        var cut = Render<ThreadReaderWidget>();

        // Remote image warning banner appears and external URL is blocked inside srcdoc.
        Assert.NotEmpty(cut.FindAll(".mln-remote-img-banner"));
        var iframe = cut.Find("iframe");
        string srcdocBefore = iframe.GetAttribute("srcdoc") ?? string.Empty;
        Assert.Contains("data-blocked-src", srcdocBefore, StringComparison.Ordinal);

        // Clicking "Load images" reloads with external image permitted.
        cut.FindAll(".mln-remote-img-banner button").First(b => b.TextContent.Contains("Load images")).Click();
        string srcdocAfter = cut.Find("iframe").GetAttribute("srcdoc") ?? string.Empty;
        Assert.Contains("https://cdn.stripe.com/receipt-logo.png", srcdocAfter, StringComparison.Ordinal);

        // Clicking "Inspect / Fork Lens" populates WorkspaceStateService.InspectedLens.
        cut.FindAll("button").First(b => b.TextContent.Contains("Inspect / Fork Lens")).Click();
        Assert.NotNull(state.InspectedLens);
        Assert.Equal("invoice-extractor", state.InspectedLens!.Id);
    }
}
