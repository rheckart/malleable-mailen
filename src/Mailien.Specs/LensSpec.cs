using YamlDotNet.Serialization;

namespace Mailien.Specs;

[YamlSerializable]
public sealed class LensSpec
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AnnotationNamespace { get; set; } = string.Empty;
    public string MatchQuery { get; set; } = string.Empty;
    public List<RegexExtractorSpec> RegexExtractors { get; set; } = [];
    public string? ExtractorScript { get; set; }
    public string? ListChipTemplate { get; set; }
    public CardTemplateSpec? Card { get; set; }
}

[YamlSerializable]
public sealed class RegexExtractorSpec
{
    public string Field { get; set; } = string.Empty;
    public string Source { get; set; } = "body";
    public string Pattern { get; set; } = string.Empty;
    public int Group { get; set; } = 1;
    public string ValueType { get; set; } = "string";
}

[YamlSerializable]
public sealed class CardTemplateSpec
{
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public string? Badge { get; set; }
    public string Severity { get; set; } = "info";
    public List<CardFieldSpec> Fields { get; set; } = [];
    public List<CardActionSpec> Actions { get; set; } = [];
}

[YamlSerializable]
public sealed class CardFieldSpec
{
    public string Label { get; set; } = string.Empty;
    public string Template { get; set; } = string.Empty;
}

[YamlSerializable]
public sealed class CardActionSpec
{
    public string Label { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public Dictionary<string, object?> Params { get; set; } = [with(StringComparer.Ordinal)];
}
