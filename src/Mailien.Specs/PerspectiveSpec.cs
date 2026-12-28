using YamlDotNet.Serialization;

namespace Mailien.Specs;

[YamlSerializable]
public sealed class PerspectiveSpec
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Icon { get; set; }
    public string? Shortcut { get; set; }
    public LayoutNode Layout { get; set; } = new();
    public LayoutNode? MobileLayout { get; set; }
}
