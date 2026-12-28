using System.Text.Json.Serialization;

namespace Mailien.Providers;

[JsonSerializable(typeof(OutboxMutationPayload))]
sealed partial class ProvidersJsonContext : JsonSerializerContext
{
}
