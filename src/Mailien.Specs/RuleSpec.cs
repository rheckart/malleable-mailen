using YamlDotNet.Serialization;

namespace Mailien.Specs;

[YamlSerializable]
public sealed class RuleSpec
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string On { get; set; } = "message.received";
    public string RunOn { get; set; } = "desktop";
    public string? Schedule { get; set; }
    public RuleConditionSpec? When { get; set; }
    public string? Script { get; set; }
    public List<RuleActionSpec> Then { get; set; } = [];
}

[YamlSerializable]
public sealed class RuleConditionSpec
{
    public string? Query { get; set; }
    public string? After { get; set; }
    public string? Before { get; set; }
    public List<string>? DaysOfWeek { get; set; }
    public List<string>? FromDomains { get; set; }
    public List<string>? SubjectContains { get; set; }
    public List<string>? HasAttachmentExts { get; set; }
    public bool? SenderInContacts { get; set; }
    public bool? HasListUnsubscribe { get; set; }
    public bool? HasUserLabels { get; set; }
    public int? DomainAgeDaysLessThan { get; set; }
    public int? ScamScoreAtLeast { get; set; }
    public RuleConditionSpec? Not { get; set; }
    public List<RuleConditionSpec>? All { get; set; }
    public List<RuleConditionSpec>? Any { get; set; }
}

[YamlSerializable]
public sealed class RuleActionSpec
{
    public string Type { get; set; } = string.Empty;
    public Dictionary<string, object?> Params { get; set; } = [with(StringComparer.Ordinal)];
}
