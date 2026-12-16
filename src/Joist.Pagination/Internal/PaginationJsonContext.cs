using System.Text.Json.Serialization;

namespace Joist.Pagination.Internal;

// Source-generated serialization keeps the package working with trimming and Native AOT.
[JsonSerializable(typeof(string[]))]
internal sealed partial class PaginationJsonContext : JsonSerializerContext
{
}
