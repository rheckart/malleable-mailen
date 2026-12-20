using System.Text.Json.Serialization;
using Mailien.Domain;

namespace Mailien.Data;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IReadOnlyList<EmailAddress>))]
[JsonSerializable(typeof(IReadOnlyList<AttachmentRecord>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(AiVerdict))]
[JsonSerializable(typeof(DomainIntelRecord))]
internal sealed partial class DataJsonContext : JsonSerializerContext
{
}
