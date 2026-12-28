using YamlDotNet.Serialization;

namespace Mailien.Specs;

[YamlSerializable]
public sealed class LayoutNode
{
    public string? Type { get; set; }
    public string? Direction { get; set; }
    public string? Component { get; set; }
    public double? Ratio { get; set; }
    public int? MinWidth { get; set; }
    public string Breakpoint { get; set; } = "all";
    public Dictionary<string, object?> Props { get; set; } = [with(StringComparer.Ordinal)];
    public List<LayoutNode> Children { get; set; } = [];
}
