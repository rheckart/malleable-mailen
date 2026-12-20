using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Mailien.Specs;

public static class WorkspaceSpecCodec
{
    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer YamlSerializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static WorkspaceSpec DeserializeYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new FormatException("Workspace spec YAML is empty.");

        var spec = YamlDeserializer.Deserialize<WorkspaceSpec>(yaml);
        return spec ?? throw new FormatException("Workspace spec YAML deserialized to null.");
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

        var spec = JsonSerializer.Deserialize<WorkspaceSpec>(json, JsonOptions);
        return spec ?? throw new FormatException("Workspace spec JSON deserialized to null.");
    }

    public static string SerializeJson(WorkspaceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return JsonSerializer.Serialize(spec, JsonOptions);
    }

    public static string ComputeSha256Hex(string canonicalYaml)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalYaml));
        return Convert.ToHexStringLower(hash);
    }
}
