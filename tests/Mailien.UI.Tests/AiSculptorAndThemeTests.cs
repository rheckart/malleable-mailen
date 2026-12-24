using System.Text.Json;
using Bunit;
using Mailien.Desktop;
using Mailien.Specs;
using Mailien.UI.Components.Widgets;
using Mailien.UI.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class AiSculptorAndThemeTests : BunitContext
{
    private sealed class FakeChatClient : IChatClient
    {
        private readonly Func<IList<ChatMessage>, string> _responder;

        public FakeChatClient(Func<IList<ChatMessage>, string> responder) => _responder = responder;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var text = _responder(messages.ToList());
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
            {
                ModelId = "fake-sculptor-1"
            };
            return Task.FromResult(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public void AiSculptorDrawerWidget_RunsDryRunSimulation_AndAppliesAndUndoesSpec()
    {
        Services.AddMailienUiServices();
        var tempState = new WorkspaceStateService();
        var originalName = tempState.ActiveSpec.Metadata.Name;

        var proposedSpec = WorkspaceSpecCodec.DeserializeYaml(tempState.ActiveSpecYaml);
        proposedSpec.Metadata.Name = "Sculpted Workspace";
        // Remove the starter pack's time-of-day rule (after: "21:00") so the assertion is deterministic at any UTC hour.
        proposedSpec.Rules.RemoveAll(r => r.Id == "quiet-evenings");
        proposedSpec.Rules.Add(new RuleSpec
        {
            Id = "tag-outages",
            Name = "Tag outages",
            Enabled = true,
            On = "message.received",
            RunOn = "both",
            When = new RuleConditionSpec { SubjectContains = ["OUTAGE"] },
            Then = [new RuleActionSpec { Type = "label", Params = new() { ["label"] = "Urgent" } }]
        });
        if (!proposedSpec.DeclaredCapabilities.Contains("write:mail_state"))
            proposedSpec.DeclaredCapabilities.Add("write:mail_state");
        var proposedYaml = WorkspaceSpecCodec.SerializeYaml(proposedSpec);
        var payloadJson = JsonSerializer.Serialize(new
        {
            spec_yaml = proposedYaml,
            diff_summary = "Renamed workspace and added outage tagging rule."
        });

        Services.AddSingleton<IChatClient>(new FakeChatClient(_ => payloadJson));
        var state = Services.GetRequiredService<WorkspaceStateService>();

        var cut = Render<AiSculptorDrawerWidget>();
        cut.Find("#mln-sculpt-prompt").Change("Add an outage tagging rule");
        cut.FindAll("button").First(b => b.TextContent.Contains("Preview Change")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Renamed workspace and added outage tagging rule.", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Dry-Run Simulation", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("1</strong> rule matches", cut.Markup, StringComparison.Ordinal);
        });

        cut.FindAll("button").First(b => b.TextContent.Contains("Apply Change")).Click();
        Assert.Equal("Sculpted Workspace", state.ActiveSpec.Metadata.Name);
        Assert.True(state.CanUndo);

        cut.FindAll("button").First(b => b.TextContent.Contains("Undo Spec")).Click();
        Assert.Equal(originalName, state.ActiveSpec.Metadata.Name);
    }

    [Fact]
    public void OmarchyThemeWatcher_ParsesColorsTomlAndShellToml()
    {
        const string colorsToml = """
            # Year of the Horse: jade palette
            mode = "dark"
            accent = "#8bcbb1"
            selection = "#2b5147"
            muted = "#64887b"
            background = "#142620"
            dark_background = "#0f1e19"
            lighter_background = "#203b31"
            foreground = "#dfede5"
            dark_foreground = "#91ad9f"
            red = "#d88d91"
            yellow = "#c5cc91"
            green = "#8bcbb1"
            """;

        var palette = OmarchyThemeWatcher.ParseColorsToml(colorsToml);
        Assert.Equal("dark", palette.Mode);
        Assert.Equal("#142620", palette.Background);
        Assert.Equal("#0f1e19", palette.BackgroundDark);
        Assert.Equal("#203b31", palette.Surface);
        Assert.Equal("#dfede5", palette.Foreground);
        Assert.Equal("#8bcbb1", palette.Accent);
        Assert.Equal("#2b5147", palette.Border);
        Assert.Equal("#d88d91", palette.Danger);

        const string lightToml = """
            mode = "light"
            background = "#fafaf8"
            foreground = "#1e2320"
            accent = "#2d6a4f"
            """;
        var lightPalette = OmarchyThemeWatcher.ParseColorsToml(lightToml);
        Assert.Equal("light", lightPalette.Mode);
        Assert.Equal("#fafaf8", lightPalette.Background);
        Assert.Equal("#2d6a4f", lightPalette.Accent);

        const string shellToml = """
            [bar]
            background = "#111111"
            text = "#eeeeee"
            [hyprland]
            active-border = "#8bcbb1"
            [font]
            base-size = 12
            """;
        var extra = OmarchyThemeWatcher.ParseShellToml(shellToml);
        Assert.Equal("#8bcbb1", extra["--accent"]);
        Assert.Equal("#111111", extra["--bg-dark"]);
        Assert.Equal("12", extra["--omarchy-base-font-size"]);
    }

    [Fact]
    public async Task DesktopHelpers_ParseFlagsAndHandleMissingDbusGracefully()
    {
        var opts = DesktopLaunchOptions.ParseArgs(["--demo", "--mcp", "--background"]);
        Assert.True(opts.Demo);
        Assert.True(opts.Mcp);
        Assert.True(opts.Background);

        await using var bridge = new LinuxDesktopBridge();
        string? receivedUri = null;
        bridge.MailtoRequested += uri => receivedUri = uri;
        bridge.HandleMailtoUri("mailto:test@example.org");
        Assert.Equal("mailto:test@example.org", receivedUri);
    }

    [Fact]
    public void WidgetHelpers_ResolveKanbanColumns_SupportsDynamicLabelSwimlanesAndShorthand()
    {
        var dynamicProps = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["source"] = "labels",
            ["includeInbox"] = true,
            ["includeUnlabeled"] = true,
            ["excludeLabels"] = new[] { "Feed" },
            ["showUnreadOnly"] = true
        };

        var dynamicCols = WidgetHelpers.ResolveKanbanColumns(dynamicProps, ["Outages", "GitHub", "Feed", "Follow Up"]);
        Assert.Equal(["Inbox", "Unlabeled", "Outages", "GitHub", "Follow Up"], dynamicCols.Select(c => c.Title).ToArray());
        Assert.Equal("in:inbox unread:true", dynamicCols[0].Query);
        Assert.Equal("in:inbox -has:userlabels unread:true", dynamicCols[1].Query);
        Assert.Equal("label:Outages unread:true", dynamicCols[2].Query);
        Assert.Equal("label:\"Follow Up\" unread:true", dynamicCols[4].Query);

        var shorthandProps = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["columns"] = new object[] { "Inbox", "Outages", "Follow Up", "label:GitHub" }
        };
        var shorthandCols = WidgetHelpers.ResolveKanbanColumns(shorthandProps, null);
        Assert.Equal(["Inbox", "Outages", "Follow Up", "GitHub"], shorthandCols.Select(c => c.Title).ToArray());
        Assert.Equal(["in:inbox", "label:Outages", "label:\"Follow Up\"", "label:GitHub"], shorthandCols.Select(c => c.Query).ToArray());
    }

    [Fact]
    public void AiSculptorDrawerWidget_SendsMailboxLabels_AutoActivatesNewTweetDeckPerspective_AndSupportsUndoAndClose()
    {
        Services.AddMailienUiServices();
        var tempState = new WorkspaceStateService();
        var proposedSpec = WorkspaceSpecCodec.DeserializeYaml(tempState.ActiveSpecYaml);
        proposedSpec.Perspectives.Add(new PerspectiveSpec
        {
            Id = "label-deck",
            Title = "Label Deck",
            Layout = new LayoutNode
            {
                Type = "split",
                Direction = "horizontal",
                Children =
                [
                    new LayoutNode
                    {
                        Component = "KanbanBoard",
                        Ratio = 3,
                        Props = new(StringComparer.Ordinal)
                        {
                            ["title"] = "Label Swimlanes",
                            ["source"] = "labels",
                            ["includeInbox"] = true
                        }
                    },
                    new LayoutNode { Component = "ThreadReader", Ratio = 2 }
                ]
            }
        });
        var payloadJson = JsonSerializer.Serialize(new
        {
            spec_yaml = WorkspaceSpecCodec.SerializeYaml(proposedSpec),
            diff_summary = "Added TweetDeck-style Label Deck perspective."
        });

        IList<ChatMessage>? capturedMessages = null;
        Services.AddSingleton<IChatClient>(new FakeChatClient(msgs =>
        {
            capturedMessages = msgs;
            return payloadJson;
        }));
        var state = Services.GetRequiredService<WorkspaceStateService>();
        var closed = false;

        var cut = Render<AiSculptorDrawerWidget>(p => p.Add(x => x.OnClose, () => closed = true));
        cut.Find("#mln-sculpt-prompt").Change("Give me a TweetDeck view with a swim lane per label");
        cut.FindAll("button").First(b => b.TextContent.Contains("Preview Change")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(capturedMessages);
            var systemMsg = capturedMessages!.First(m => m.Role == ChatRole.System).Text ?? string.Empty;
            var userMsg = capturedMessages!.First(m => m.Role == ChatRole.User).Text ?? string.Empty;
            Assert.Contains("source: labels", systemMsg, StringComparison.Ordinal);
            Assert.Contains("Outages", userMsg, StringComparison.Ordinal);
            Assert.Contains("GitHub", userMsg, StringComparison.Ordinal);
            Assert.Contains("Currently active perspective id: mail", userMsg, StringComparison.Ordinal);
            Assert.Contains("Added TweetDeck-style Label Deck perspective.", cut.Markup, StringComparison.Ordinal);
        });

        cut.FindAll("button").First(b => b.TextContent.Contains("Apply Change")).Click();
        Assert.Equal("label-deck", state.ActivePerspectiveId);
        Assert.True(state.CanUndo);

        cut.FindAll("button").First(b => b.TextContent.Contains("Undo & Close")).Click();
        Assert.Equal("mail", state.ActivePerspectiveId);
        Assert.True(closed);
    }
}
