using System.Globalization;
using System.Text;
using System.Text.Json;
using Joist.Pagination.Internal;

namespace Joist.Pagination;

/// <summary>Encodes key values into an opaque, URL-safe cursor and back.</summary>
internal static class CursorCodec
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Encode(params string[] parts)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(parts, PaginationJsonContext.Default.StringArray);
        return Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string[] Decode(string cursor, int expectedParts)
    {
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            var parts = JsonSerializer.Deserialize(Convert.FromBase64String(base64), PaginationJsonContext.Default.StringArray);
            if (parts is null || parts.Length != expectedParts || Array.Exists(parts, p => p is null))
            {
                throw new InvalidCursorException("The cursor does not match this query.");
            }

            return parts;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or DecoderFallbackException)
        {
            throw new InvalidCursorException("The cursor is not valid.", ex);
        }
    }

    public static string Format<TKey>(TKey value) => value switch
    {
        null => throw new InvalidOperationException(
            "Cursor pagination keys must not be null. Use a non-nullable column, or add a unique tie-breaker such as Id."),
        string s => s,
        Guid g => g.ToString("N"),
        DateTime d => d.ToString("O", Invariant),
        DateTimeOffset d => d.ToString("O", Invariant),
        DateOnly d => d.ToString("O", Invariant),
        TimeOnly t => t.ToString("O", Invariant),
        Enum e => Convert.ToInt64(e, Invariant).ToString(Invariant),
        IFormattable f => f.ToString(null, Invariant),
        _ => throw new NotSupportedException($"Type {typeof(TKey)} cannot be used as a cursor key."),
    };

    public static TKey Parse<TKey>(string text)
    {
        var type = Nullable.GetUnderlyingType(typeof(TKey)) ?? typeof(TKey);
        try
        {
            object value = type switch
            {
                _ when type == typeof(string) => text,
                _ when type == typeof(int) => int.Parse(text, NumberStyles.Integer, Invariant),
                _ when type == typeof(long) => long.Parse(text, NumberStyles.Integer, Invariant),
                _ when type == typeof(short) => short.Parse(text, NumberStyles.Integer, Invariant),
                _ when type == typeof(byte) => byte.Parse(text, NumberStyles.Integer, Invariant),
                _ when type == typeof(uint) => uint.Parse(text, NumberStyles.Integer, Invariant),
                _ when type == typeof(ulong) => ulong.Parse(text, NumberStyles.Integer, Invariant),
                _ when type == typeof(decimal) => decimal.Parse(text, NumberStyles.Number, Invariant),
                _ when type == typeof(double) => double.Parse(text, NumberStyles.Float, Invariant),
                _ when type == typeof(float) => float.Parse(text, NumberStyles.Float, Invariant),
                _ when type == typeof(Guid) => Guid.ParseExact(text, "N"),
                _ when type == typeof(DateTime) => DateTime.Parse(text, Invariant, DateTimeStyles.RoundtripKind),
                _ when type == typeof(DateTimeOffset) => DateTimeOffset.Parse(text, Invariant, DateTimeStyles.RoundtripKind),
                _ when type == typeof(DateOnly) => DateOnly.ParseExact(text, "O", Invariant),
                _ when type == typeof(TimeOnly) => TimeOnly.ParseExact(text, "O", Invariant),
                _ when type.IsEnum => Enum.ToObject(type, long.Parse(text, NumberStyles.Integer, Invariant)),
                _ => throw new NotSupportedException($"Type {typeof(TKey)} cannot be used as a cursor key."),
            };
            return (TKey)value;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new InvalidCursorException("The cursor is not valid.", ex);
        }
    }
}
