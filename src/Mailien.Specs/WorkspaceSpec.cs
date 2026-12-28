using YamlDotNet.Serialization;

namespace Mailien.Specs;

[YamlSerializable]
public sealed class WorkspaceSpec
{
    public int SpecVersion { get; set; } = 1;
    public SpecMetadata Metadata { get; set; } = new();
    public ThemeSpec Theme { get; set; } = new();
    public List<PerspectiveSpec> Perspectives { get; set; } = [];
    public List<KeymapSpec> Keymaps { get; set; } = [];
    public List<RuleSpec> Rules { get; set; } = [];
    public List<LensSpec> Lenses { get; set; } = [];
    public List<McpExportSpec> McpExports { get; set; } = [];
    public Dictionary<string, List<ContextMenuItemSpec>> ContextMenus { get; set; } = [with(StringComparer.Ordinal)];
    public List<string> DeclaredCapabilities { get; set; } = [];
}

[YamlSerializable]
public sealed class SpecMetadata
{
    public string Name { get; set; } = string.Empty;
    public string? Slug { get; set; }
    public string Description { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Author { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
}

[YamlSerializable]
public sealed class ThemeSpec
{
    public string Source { get; set; } = "omarchy";
    public string? Accent { get; set; }
    public string Density { get; set; } = "comfortable";
    public double FontScale { get; set; } = 1.0;
    public Dictionary<string, string> Tokens { get; set; } = [with(StringComparer.Ordinal)];
}
