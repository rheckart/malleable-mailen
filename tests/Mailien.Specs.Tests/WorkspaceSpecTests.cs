using Mailien.Scripting;
using Xunit;

namespace Mailien.Specs.Tests;

public sealed class WorkspaceSpecTests
{
    static string FindPacksDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "packs");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate 'packs' directory.");
    }

    [Fact]
    public void YamlAndJson_RoundTrip_PreservesSpec()
    {
        var original = new WorkspaceSpec
        {
            SpecVersion = 1,
            Metadata = new SpecMetadata
            {
                Name = "Test Workspace",
                Slug = "test-workspace",
                Description = "Round-trip check",
                Version = "1.2.3",
                Author = "Rob",
                Tags = ["test", "omarchy"]
            },
            Theme = new ThemeSpec
            {
                Source = "omarchy",
                Accent = "#7c3aed",
                Density = "compact",
                FontScale = 1.05
            },
            Perspectives =
            [
                new PerspectiveSpec
                {
                    Id = "main",
                    Title = "Main",
                    Shortcut = "Ctrl+1",
                    Layout = new LayoutNode
                    {
                        Type = "split",
                        Direction = "horizontal",
                        Children =
                        [
                            new LayoutNode { Component = "QueryThreadList", Ratio = 2, Props = new() { ["query"] = "in:inbox" } },
                            new LayoutNode { Component = "ThreadReader", Ratio = 3 }
                        ]
                    },
                    MobileLayout = new LayoutNode { Component = "QueryThreadList" }
                }
            ],
            Rules =
            [
                new RuleSpec
                {
                    Id = "mute-night",
                    Name = "Mute after 21:00",
                    On = "message.received",
                    RunOn = "both",
                    When = new RuleConditionSpec { After = "21:00", Not = new RuleConditionSpec { SenderInContacts = true } },
                    Then = [new RuleActionSpec { Type = "suppress_notification" }]
                }
            ],
            DeclaredCapabilities = ["read:contacts", "read:mail", "action:notify"]
        };

        string yaml = WorkspaceSpecCodec.SerializeYaml(original);
        var fromYaml = WorkspaceSpecCodec.DeserializeYaml(yaml);
        Assert.True(WorkspaceSpecValidator.Validate(fromYaml).IsValid);
        Assert.Equal("test-workspace", fromYaml.Metadata.Slug);
        Assert.Equal("#7c3aed", fromYaml.Theme.Accent);
        Assert.Equal(2, fromYaml.Perspectives[0].Layout.Children.Count);
        Assert.Equal("21:00", fromYaml.Rules[0].When?.After);

        string json = WorkspaceSpecCodec.SerializeJson(fromYaml);
        var fromJson = WorkspaceSpecCodec.DeserializeJson(json);
        Assert.True(WorkspaceSpecValidator.Validate(fromJson).IsValid);
        Assert.Equal("Main", fromJson.Perspectives[0].Title);
        Assert.Equal(WorkspaceSpecCodec.ComputeSha256Hex(yaml), WorkspaceSpecCodec.ComputeSha256Hex(WorkspaceSpecCodec.SerializeYaml(fromYaml)));
    }

    [Fact]
    public void ContextMenus_RoundTripAndValidate()
    {
        var spec = new WorkspaceSpec
        {
            SpecVersion = 1,
            Perspectives =
            [
                new PerspectiveSpec { Id = "main", Title = "Main", Layout = new LayoutNode { Component = "QueryThreadList" } }
            ],
            ContextMenus = new(StringComparer.Ordinal)
            {
                [ContextMenuDefaults.ThreadRowMenuKey] = ContextMenuDefaults.ThreadRow()
            }
        };

        spec.ContextMenus[ContextMenuDefaults.ThreadRowMenuKey].Add(new ContextMenuItemSpec
        {
            Id = "vip-triage",
            Label = "Mark Read + VIP + Archive",
            MacroSteps = ["mark_read", "label:VIP", "archive"]
        });

        string yaml = WorkspaceSpecCodec.SerializeYaml(spec);
        var parsed = WorkspaceSpecCodec.DeserializeYaml(yaml);
        var valid = WorkspaceSpecValidator.Validate(parsed);
        Assert.True(valid.IsValid, string.Join("\n", valid.Errors.Select(e => $"{e.Code}: {e.Message}")));

        var items = parsed.ContextMenus[ContextMenuDefaults.ThreadRowMenuKey];
        Assert.Equal(ContextMenuDefaults.ThreadRow().Count + 1, items.Count);
        Assert.Equal("Unstar", items.First(i => i.Id == "star").AltLabel);
        Assert.Equal(["mark_read", "label:VIP", "archive"], items.First(i => i.Id == "vip-triage").MacroSteps);

        // Invalid context menu cases: MLNSPEC070 (empty name), MLNSPEC071 (empty label), MLNSPEC072 (empty action & macroSteps)
        var invalid = new WorkspaceSpec
        {
            SpecVersion = 1,
            Perspectives =
            [
                new PerspectiveSpec { Id = "main", Title = "Main", Layout = new LayoutNode { Component = "QueryThreadList" } }
            ],
            ContextMenus = new(StringComparer.Ordinal)
            {
                [""] = [new ContextMenuItemSpec { Id = "empty-key", Label = "X", Action = "archive" }],
                ["threadRow"] =
                [
                    new ContextMenuItemSpec { Id = "no-label", Label = "", Action = "archive" },
                    new ContextMenuItemSpec { Id = "no-action", Label = "Do nothing" }
                ]
            }
        };

        var invalidResult = WorkspaceSpecValidator.Validate(invalid);
        Assert.False(invalidResult.IsValid);
        Assert.Contains(invalidResult.Errors, e => e.Code == "MLNSPEC070");
        Assert.Contains(invalidResult.Errors, e => e.Code == "MLNSPEC071");
        Assert.Contains(invalidResult.Errors, e => e.Code == "MLNSPEC072");
    }

    [Fact]
    public void Validator_CatchesSchemaErrors()
    {
        var deepNode = new LayoutNode { Component = "ThreadReader" };
        for (int i = 0; i < WorkspaceSpecValidator.MaxLayoutDepth + 1; i++)
        {
            deepNode = new LayoutNode { Type = "stack", Children = [deepNode] };
        }

        var invalid = new WorkspaceSpec
        {
            SpecVersion = 99,
            Metadata = new SpecMetadata { Slug = "BAD SLUG!" },
            Theme = new ThemeSpec { Source = "neon", Density = "huge", FontScale = 5.0 },
            Perspectives =
            [
                new PerspectiveSpec { Id = "dup", Title = "One", Layout = new LayoutNode { Component = "FakeWidget" } },
                new PerspectiveSpec { Id = "dup", Title = "Two", Layout = deepNode }
            ],
            Rules =
            [
                new RuleSpec
                {
                    Id = "r1",
                    On = "nope.event",
                    RunOn = "moon",
                    When = new RuleConditionSpec { After = "25:99", Before = "abc" },
                    Then = [new RuleActionSpec { Type = "explode" }]
                },
                new RuleSpec
                {
                    Id = "r1",
                    On = "schedule.cron",
                    Then = [new RuleActionSpec { Type = "archive" }]
                }
            ],
            Lenses =
            [
                new LensSpec
                {
                    Id = "l1",
                    AnnotationNamespace = "ns",
                    RegexExtractors =
                    [
                        new RegexExtractorSpec { Field = "bad", Source = "body", Pattern = "[unclosed" }
                    ]
                },
                new LensSpec { Id = "l1", AnnotationNamespace = "" }
            ]
        };

        var result = WorkspaceSpecValidator.Validate(invalid);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC001"); // specVersion
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC002"); // slug
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC012"); // dup perspective
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC014"); // depth
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC019"); // unregistered component
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC021"); // dup rule
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC023"); // bad event
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC024"); // bad runOn
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC025"); // missing cron schedule
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC028"); // bad action
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC029"); // bad time
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC031"); // dup lens
        Assert.Contains(result.Errors, e => e.Code == "MLNSPEC038"); // bad regex
    }

    [Theory]
    [InlineData("classic-omamail.mailien.yaml", true)]
    [InlineData("auto-label-inbox.mailien.yaml", true)]
    [InlineData("hey-screener.mailien.yaml", true)]
    [InlineData("dev-triage.mailien.yaml", true)]
    [InlineData("finance-receipts.mailien.yaml", true)]
    public void StarterPacks_DeserializeValidateAndPassLuaSecurity(string fileName, bool expectAotSafe)
    {
        string path = Path.Combine(FindPacksDirectory(), fileName);
        Assert.True(File.Exists(path), $"Starter pack missing: {path}");

        string yaml = File.ReadAllText(path);
        var spec = WorkspaceSpecCodec.DeserializeYaml(yaml);
        var validation = WorkspaceSpecValidator.Validate(spec);
        Assert.True(validation.IsValid, string.Join("\n", validation.Errors.Select(e => $"{e.Code} {e.Path}: {e.Message}")));

        var compiler = new LuaScriptEngine();
        var analysis = compiler.AnalyzeWorkspaceSpec(spec);
        Assert.True(analysis.IsValid, string.Join("\n", analysis.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Equal(expectAotSafe, analysis.Capabilities.IsAotMobileSafe);
    }

    [Fact]
    public void WorkspaceSpecComposer_MergesOverlayRulesLensesAndCapabilities_PreservingBaseLayout()
    {
        string packsDir = FindPacksDirectory();
        var classic = WorkspaceSpecCodec.DeserializeYaml(File.ReadAllText(Path.Combine(packsDir, "classic-omamail.mailien.yaml")));
        var autoLabel = WorkspaceSpecCodec.DeserializeYaml(File.ReadAllText(Path.Combine(packsDir, "auto-label-inbox.mailien.yaml")));
        var finance = WorkspaceSpecCodec.DeserializeYaml(File.ReadAllText(Path.Combine(packsDir, "finance-receipts.mailien.yaml")));

        var composed = WorkspaceSpecComposer.Compose(classic, [classic, autoLabel, finance]);

        // Base perspectives & metadata preserved (not overwritten by overlays)
        Assert.Equal("classic-omamail", composed.Metadata.Slug);
        Assert.Equal(classic.Perspectives.Select(p => p.Id), composed.Perspectives.Select(p => p.Id));

        // Rules merged & deduplicated (no duplicate classic rules when classic is passed as overlay too)
        Assert.Contains(composed.Rules, r => r.Id == "quiet-evenings");
        Assert.Contains(composed.Rules, r => r.Id == "auto-classify-inbox");
        Assert.Contains(composed.Rules, r => r.Id == "auto-archive-small-receipts");
        Assert.Equal(1, composed.Rules.Count(r => r.Id == "quiet-evenings"));

        // Lenses & MCP exports merged
        Assert.Contains(composed.Lenses, l => l.Id == "otp-code");
        Assert.Contains(composed.Lenses, l => l.Id == "invoice-extractor");
        Assert.Contains(composed.McpExports, m => m.Id == "unpaid-invoices");
        Assert.Contains("write:mail_state", composed.DeclaredCapabilities);

        var validation = WorkspaceSpecValidator.Validate(composed);
        Assert.True(validation.IsValid, string.Join("\n", validation.Errors.Select(e => $"{e.Code}: {e.Message}")));
    }

    [Fact]
    public void PropsAndParams_NestedSequencesAndMappings_RoundTripYamlAndJson()
    {
        var original = new WorkspaceSpec
        {
            SpecVersion = 1,
            Perspectives =
            [
                new PerspectiveSpec
                {
                    Id = "board",
                    Title = "Board",
                    Layout = new LayoutNode
                    {
                        Component = "KanbanBoard",
                        Props = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["title"] = "Triage",
                            ["showUnreadOnly"] = true,
                            ["maxColumns"] = 3,
                            ["ratio"] = 1.5,
                            ["fields"] = new List<object?> { "vendor", "amount" },
                            ["columns"] = new List<object?>
                            {
                                new Dictionary<string, object?>(StringComparer.Ordinal)
                                {
                                    ["title"] = "Urgent",
                                    ["query"] = "label:Outages"
                                }
                            }
                        }
                    }
                }
            ]
        };

        string yaml = WorkspaceSpecCodec.SerializeYaml(original);
        var fromYaml = WorkspaceSpecCodec.DeserializeYaml(yaml);
        var yamlProps = fromYaml.Perspectives[0].Layout.Props;

        Assert.Equal("Triage", yamlProps["title"]);
        Assert.Equal("true", yamlProps["showUnreadOnly"]?.ToString()?.ToLowerInvariant());
        Assert.Equal("3", yamlProps["maxColumns"]?.ToString());
        Assert.Equal("1.5", yamlProps["ratio"]?.ToString());

        var yamlFields = Assert.IsType<List<object>>(yamlProps["fields"]);
        Assert.Equal(["vendor", "amount"], [.. yamlFields.Select(x => x?.ToString() ?? string.Empty)]);

        var yamlCols = Assert.IsType<List<object>>(yamlProps["columns"]);
        var yamlCol = Assert.IsType<System.Collections.IDictionary>(Assert.Single(yamlCols), exactMatch: false);
        Assert.Equal("Urgent", yamlCol["title"]?.ToString());
        Assert.Equal("label:Outages", yamlCol["query"]?.ToString());

        string json = WorkspaceSpecCodec.SerializeJson(fromYaml);
        var fromJson = WorkspaceSpecCodec.DeserializeJson(json);
        var jsonProps = fromJson.Perspectives[0].Layout.Props;

        Assert.Equal("Triage", jsonProps["title"]?.ToString());
        var jsonFields = Assert.IsType<System.Text.Json.JsonElement>(jsonProps["fields"]);
        Assert.Equal(System.Text.Json.JsonValueKind.Array, jsonFields.ValueKind);
        Assert.Equal(["vendor", "amount"], [.. jsonFields.EnumerateArray().Select(e => e.GetString() ?? string.Empty)]);

        var jsonCols = Assert.IsType<System.Text.Json.JsonElement>(jsonProps["columns"]);
        Assert.Equal(System.Text.Json.JsonValueKind.Array, jsonCols.ValueKind);
        var jsonCol = Assert.Single(jsonCols.EnumerateArray());
        Assert.Equal("Urgent", jsonCol.GetProperty("title").GetString());
        Assert.Equal("label:Outages", jsonCol.GetProperty("query").GetString());
    }
}
