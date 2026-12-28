using System.Text.Json.Serialization;
using Mailien.Domain;

namespace Mailien.AI;

[JsonSerializable(typeof(ScamContext))]
sealed partial class AiJsonContext : JsonSerializerContext
{
}
