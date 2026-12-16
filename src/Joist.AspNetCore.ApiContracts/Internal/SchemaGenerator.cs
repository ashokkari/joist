using System.ComponentModel.DataAnnotations;
using System.IO.Pipelines;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;

namespace Joist.AspNetCore.ApiContracts.Internal;

/// <summary>Describes .NET types as JSON shapes, the way System.Text.Json reads and writes them.</summary>
internal sealed class SchemaGenerator
{
    private readonly JsonSerializerOptions _options;
    private readonly SortedDictionary<string, ApiObject> _schemas;
    private readonly HashSet<string> _usedNames;
    private readonly Dictionary<Type, string> _names = [];
    private readonly NullabilityInfoContext _nullability = new();

    public SchemaGenerator(JsonSerializerOptions options, SortedDictionary<string, ApiObject> schemas, HashSet<string> usedNames)
    {
        // A copy, so reading metadata never locks or changes the app's own options.
        _options = new JsonSerializerOptions(options);
        _options.TypeInfoResolver ??= new DefaultJsonTypeInfoResolver();
        _schemas = schemas;
        _usedNames = usedNames;
    }

    public ApiSchema For(Type type, bool nullable)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return For(underlying, nullable: true);
        }

        if (Unwrap(type) is { } inner)
        {
            return For(inner, nullable);
        }

        if (Primitive(type, nullable) is { } primitive)
        {
            return primitive;
        }

        if (type.IsEnum)
        {
            return EnumSchema(type, nullable);
        }

        JsonTypeInfo info;
        try
        {
            info = _options.GetTypeInfo(type);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return new ApiSchema { Type = "any", Format = Friendly(type), Nullable = nullable };
        }

        return info.Kind switch
        {
            JsonTypeInfoKind.Enumerable => new ApiSchema { Type = "array", Nullable = nullable, Items = For(ElementType(type), nullable: false) },
            JsonTypeInfoKind.Dictionary => new ApiSchema { Type = "dictionary", Nullable = nullable, Items = For(DictionaryValueType(type), nullable: false) },
            JsonTypeInfoKind.Object => new ApiSchema { Type = "object", Nullable = nullable, Ref = ObjectRef(type, info) },
            // A custom converter decides the shape; Joist can't see it.
            _ => new ApiSchema { Type = "any", Format = Friendly(type), Nullable = nullable },
        };
    }

    private string ObjectRef(Type type, JsonTypeInfo info)
    {
        if (_names.TryGetValue(type, out var existing))
        {
            return existing;
        }

        var name = Friendly(type);
        for (var i = 2; !_usedNames.Add(name); i++)
        {
            name = Friendly(type) + i;
        }

        _names[type] = name;
        var schema = new ApiObject { ClrType = type.FullName ?? type.Name };
        _schemas[name] = schema;

        foreach (var property in info.Properties)
        {
            if (property.Get is null && property.Set is null)
            {
                continue;
            }

            var member = property.AttributeProvider as MemberInfo;
            schema.Properties[property.Name] = new ApiProperty
            {
                Required = property.IsRequired || member?.GetCustomAttribute<RequiredAttribute>() is not null,
                Schema = For(property.PropertyType, IsNullable(member, property.PropertyType)),
            };
        }

        return name;
    }

    private bool IsNullable(MemberInfo? member, Type type)
    {
        if (type.IsValueType)
        {
            return Nullable.GetUnderlyingType(type) is not null;
        }

        try
        {
            var info = member switch
            {
                PropertyInfo p => _nullability.Create(p),
                FieldInfo f => _nullability.Create(f),
                _ => null,
            };

            // Unknown means the code has no nullable annotations: treat it as "may be null", like the runtime does.
            return info is null || info.ReadState != NullabilityState.NotNull;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return true;
        }
    }

    private ApiSchema EnumSchema(Type type, bool nullable)
    {
        var values = Enum.GetValues(type).Cast<object>()
            .Select(value => JsonSerializer.Serialize(value, type, _options))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var isString = values.Count > 0 && values[0].StartsWith('"');
        return new ApiSchema { Type = isString ? "string" : "integer", Nullable = nullable, Enum = values };
    }

    // JsonTypeInfo.ElementType only exists from .NET 9, so read collection types from their interfaces.
    private static Type ElementType(Type type)
    {
        if (type.IsArray)
        {
            return type.GetElementType()!;
        }

        return GenericArgument(type, typeof(IEnumerable<>), 0)
            ?? GenericArgument(type, typeof(IAsyncEnumerable<>), 0)
            ?? typeof(object);
    }

    private static Type DictionaryValueType(Type type) =>
        GenericArgument(type, typeof(IDictionary<,>), 1)
        ?? GenericArgument(type, typeof(IReadOnlyDictionary<,>), 1)
        ?? typeof(object);

    private static Type? GenericArgument(Type type, Type genericInterface, int index)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == genericInterface)
        {
            return type.GetGenericArguments()[index];
        }

        return type.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == genericInterface)
            ?.GetGenericArguments()[index];
    }

    // Types whose JSON is their inner type's JSON.
    private static Type? Unwrap(Type type)
    {
        if (!type.IsGenericType)
        {
            return null;
        }

        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(Task<>) || definition == typeof(ValueTask<>)
            ? type.GetGenericArguments()[0]
            : null;
    }

    private static ApiSchema? Primitive(Type type, bool nullable)
    {
        (string Type, string? Format)? shape = type switch
        {
            _ when type == typeof(string) || type == typeof(char) => ("string", null),
            _ when type == typeof(bool) => ("boolean", null),
            _ when type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) || type == typeof(int) => ("integer", "int32"),
            _ when type == typeof(uint) || type == typeof(long) => ("integer", "int64"),
            _ when type == typeof(ulong) || type == typeof(Int128) || type == typeof(UInt128) => ("integer", "int128"),
            _ when type == typeof(float) || type == typeof(Half) => ("number", "float"),
            _ when type == typeof(double) => ("number", "double"),
            _ when type == typeof(decimal) => ("number", "decimal"),
            _ when type == typeof(Guid) => ("string", "uuid"),
            _ when type == typeof(DateTime) || type == typeof(DateTimeOffset) => ("string", "date-time"),
            _ when type == typeof(DateOnly) => ("string", "date"),
            _ when type == typeof(TimeOnly) => ("string", "time"),
            _ when type == typeof(TimeSpan) => ("string", "duration"),
            _ when type == typeof(Uri) => ("string", "uri"),
            _ when type == typeof(byte[]) => ("string", "byte"),
            _ when typeof(IFormFile).IsAssignableFrom(type) || typeof(IFormFileCollection).IsAssignableFrom(type)
                || typeof(Stream).IsAssignableFrom(type) || type == typeof(PipeReader) => ("string", "binary"),
            _ when type == typeof(object) || type == typeof(JsonElement) || type == typeof(JsonDocument) || typeof(JsonNode).IsAssignableFrom(type) => ("any", null),
            _ => null,
        };

        return shape is { } s ? new ApiSchema { Type = s.Type, Format = s.Format, Nullable = nullable } : null;
    }

    internal static string Friendly(Type type)
    {
        if (type.IsArray)
        {
            return Friendly(type.GetElementType()!) + "Array";
        }

        if (!type.IsGenericType)
        {
            return type.Name;
        }

        var name = type.Name[..type.Name.IndexOf('`')];
        return name + "Of" + string.Join("And", type.GetGenericArguments().Select(Friendly));
    }
}
