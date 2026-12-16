using System.Text.Json.Serialization;

namespace Joist.AspNetCore.Idempotency.Internal;

// Source-generated serialization keeps the package working with trimming and Native AOT.
[JsonSerializable(typeof(StoredIdempotencyEntry))]
internal sealed partial class IdempotencyJsonContext : JsonSerializerContext
{
}
