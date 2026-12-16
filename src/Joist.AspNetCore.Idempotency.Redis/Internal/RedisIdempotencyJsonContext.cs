using System.Text.Json.Serialization;

namespace Joist.AspNetCore.Idempotency.Redis.Internal;

// Source-generated serialization keeps the package working with trimming and Native AOT.
[JsonSerializable(typeof(IdempotencyRecord))]
internal sealed partial class RedisIdempotencyJsonContext : JsonSerializerContext
{
}
