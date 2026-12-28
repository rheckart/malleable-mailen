using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Mailien.Specs;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(WorkspaceSpec))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<object, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(JsonElement))]
sealed partial class WorkspaceSpecJsonContext : JsonSerializerContext
{
}

public static class WorkspaceSpecCodec
{
    static readonly StaticContext YamlContext = new DynamicWorkspaceSpecYamlContext(new WorkspaceSpecYamlContext());

    static readonly IDeserializer YamlDeserializer = new StaticDeserializerBuilder(YamlContext)
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    static readonly ISerializer YamlSerializer = new StaticSerializerBuilder(YamlContext)
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    public static WorkspaceSpec DeserializeYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new FormatException("Workspace spec YAML is empty.");

        var spec = YamlDeserializer.Deserialize<WorkspaceSpec>(yaml);
        return spec ?? throw new FormatException("Workspace spec YAML deserialized to null.");
    }

    public static LensSpec DeserializeLensYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new FormatException("Lens spec YAML is empty.");

        var lens = YamlDeserializer.Deserialize<LensSpec>(yaml);
        return lens ?? throw new FormatException("Lens spec YAML deserialized to null.");
    }

    public static string SerializeYaml(WorkspaceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return YamlSerializer.Serialize(spec);
    }

    public static WorkspaceSpec DeserializeJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("Workspace spec JSON is empty.");

        var spec = JsonSerializer.Deserialize(json, WorkspaceSpecJsonContext.Default.WorkspaceSpec);
        return spec ?? throw new FormatException("Workspace spec JSON deserialized to null.");
    }

    public static string SerializeJson(WorkspaceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return JsonSerializer.Serialize(spec, WorkspaceSpecJsonContext.Default.WorkspaceSpec);
    }

    public static string ComputeSha256Hex(string canonicalYaml)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalYaml));
        return Convert.ToHexStringLower(hash);
    }
}
