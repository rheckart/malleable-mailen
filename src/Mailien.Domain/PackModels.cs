using System.Text.Json.Serialization;

namespace Mailien.Domain;

public sealed record CapabilityManifest(
    [property: JsonPropertyName("reads")] IReadOnlyList<string> Reads,
    [property: JsonPropertyName("writes")] IReadOnlyList<string> Writes,
    [property: JsonPropertyName("actions")] IReadOnlyList<string> Actions,
    [property: JsonPropertyName("script_count")] int ScriptCount,
    [property: JsonPropertyName("requires_jit_runtime")] bool RequiresJitRuntime,
    [property: JsonPropertyName("is_aot_mobile_safe")] bool IsAotMobileSafe)
{
    public IEnumerable<string> AllCapabilities() =>
        Reads.Concat(Writes).Concat(Actions).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
}

public sealed record PackRecord(
    Guid Id,
    string Slug,
    Guid OwnerUserId,
    string Name,
    string Description,
    string Version,
    string Visibility,
    IReadOnlyList<string> Tags,
    string SpecYaml,
    CapabilityManifest Capabilities,
    string Sha256,
    int Downloads,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
