namespace Mailien.Specs;

public sealed class KeymapSpec
{
    public string Keys { get; set; } = string.Empty;
    public string? Context { get; set; }
    public string Description { get; set; } = string.Empty;
    public List<string> Actions { get; set; } = [];
}

public sealed class McpExportSpec
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = "resource";
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Query { get; set; }
    public string? AnnotationNamespace { get; set; }
    public string? ActionType { get; set; }
    public bool ReadOnly { get; set; } = true;
}
