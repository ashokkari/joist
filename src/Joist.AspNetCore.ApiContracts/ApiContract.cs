using System.Text.Json;
using System.Text.Json.Serialization;
using Joist.AspNetCore.ApiContracts.Internal;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace Joist.AspNetCore.ApiContracts;

/// <summary>
/// What an API promises its clients: every endpoint with its parameters, request body and responses, and the
/// JSON shape of every type they use. Save it as a baseline, then compare later versions against it.
/// </summary>
public sealed class ApiContract
{
    /// <summary>Version of the file format.</summary>
    public int FormatVersion { get; init; } = 1;

    /// <summary>The endpoints, sorted by route and method.</summary>
    public List<ApiEndpoint> Endpoints { get; init; } = [];

    /// <summary>Object types used by the endpoints, by name. Schemas refer to them with <see cref="ApiSchema.Ref"/>.</summary>
    public SortedDictionary<string, ApiObject> Schemas { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads the contract of a running app from ASP.NET Core's API explorer. Works for Minimal APIs and controllers.
    /// </summary>
    /// <param name="services">The app's services, such as <c>app.Services</c> or <c>WebApplicationFactory.Services</c>.</param>
    /// <param name="include">Optional filter: return false to leave an endpoint out, such as internal or health endpoints.</param>
    /// <exception cref="InvalidOperationException">The API explorer isn't registered.</exception>
    public static ApiContract FromServices(IServiceProvider services, Func<ApiDescription, bool>? include = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return ContractReader.Read(services, include);
    }

    /// <summary>Serializes the contract to indented, stably ordered JSON, suitable for source control.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, s_json);

    /// <summary>Reads a contract written by <see cref="ToJson"/>.</summary>
    public static ApiContract FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var contract = JsonSerializer.Deserialize<ApiContract>(json, s_json)
            ?? throw new JsonException("The API contract file is empty.");
        if (contract.FormatVersion != 1)
        {
            throw new NotSupportedException($"API contract format version {contract.FormatVersion} isn't supported by this version of Joist.AspNetCore.ApiContracts.");
        }

        return contract;
    }

    /// <summary>Writes the contract to a file, creating the folder if needed.</summary>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Write then move, so a parallel test run never reads half a file.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, ToJson() + Environment.NewLine);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Reads a contract file.</summary>
    public static ApiContract Load(string path) => FromJson(File.ReadAllText(path));

    internal ApiObject? Resolve(string? name) => name is not null && Schemas.TryGetValue(name, out var schema) ? schema : null;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // The file is only read by Joist and people: keep '+' and '<' readable instead of \u002B.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };
}

/// <summary>One endpoint: an HTTP method on a route.</summary>
public sealed class ApiEndpoint
{
    /// <summary>The HTTP method, such as GET, or ANY.</summary>
    public required string Method { get; init; }

    /// <summary>The route template, such as <c>/orders/{id}</c>.</summary>
    public required string Route { get; init; }

    /// <summary>Path, query, header and form parameters.</summary>
    public List<ApiParameter> Parameters { get; init; } = [];

    /// <summary>The JSON request body, if the endpoint reads one.</summary>
    public ApiRequestBody? RequestBody { get; init; }

    /// <summary>The documented responses, by status code.</summary>
    public List<ApiResponse> Responses { get; init; } = [];

    /// <summary>"METHOD /route", as shown in reports.</summary>
    public override string ToString() => $"{Method} {Route}";
}

/// <summary>A parameter that isn't the body.</summary>
public sealed class ApiParameter
{
    /// <summary>The name clients send.</summary>
    public required string Name { get; init; }

    /// <summary>Where it is sent: path, query, header or form.</summary>
    public required string In { get; init; }

    /// <summary>True when clients must send it.</summary>
    public bool Required { get; init; }

    /// <summary>Its type.</summary>
    public required ApiSchema Schema { get; init; }
}

/// <summary>A JSON request body.</summary>
public sealed class ApiRequestBody
{
    /// <summary>True when clients must send a body.</summary>
    public bool Required { get; init; }

    /// <summary>Its type.</summary>
    public required ApiSchema Schema { get; init; }
}

/// <summary>A documented response.</summary>
public sealed class ApiResponse
{
    /// <summary>The status code.</summary>
    public int StatusCode { get; init; }

    /// <summary>The body's type, or null for a response without a body.</summary>
    public ApiSchema? Schema { get; init; }
}

/// <summary>The JSON shape of a value.</summary>
public sealed class ApiSchema
{
    /// <summary>
    /// The JSON type: string, integer, number, boolean, array, dictionary, object (with <see cref="Ref"/>),
    /// or any (anything goes).
    /// </summary>
    public required string Type { get; init; }

    /// <summary>A refinement of the type, such as int64, date-time or uuid.</summary>
    public string? Format { get; init; }

    /// <summary>True when the value can be null.</summary>
    public bool Nullable { get; init; }

    /// <summary>For objects: the name of the type in <see cref="ApiContract.Schemas"/>.</summary>
    public string? Ref { get; init; }

    /// <summary>For arrays: the element type. For dictionaries: the value type.</summary>
    public ApiSchema? Items { get; init; }

    /// <summary>For enums: every allowed value, as JSON (for example <c>"Pending"</c> or <c>2</c>).</summary>
    public List<string>? Enum { get; init; }

    /// <summary>A short description, such as <c>array of Order</c>.</summary>
    public override string ToString() => Type switch
    {
        "object" => Ref ?? "object",
        "array" => $"array of {Items}",
        "dictionary" => $"dictionary of {Items}",
        _ => Format is null ? Type : $"{Type} ({Format})",
    } + (Nullable ? "?" : string.Empty);
}

/// <summary>An object type's properties.</summary>
public sealed class ApiObject
{
    /// <summary>The .NET type it was read from, for reference. It isn't compared: renaming a type isn't a change for clients.</summary>
    public string? ClrType { get; init; }

    /// <summary>The JSON properties, by JSON name.</summary>
    public SortedDictionary<string, ApiProperty> Properties { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>A JSON property of an object.</summary>
public sealed class ApiProperty
{
    /// <summary>True when the property must be present: C# <c>required</c>, <c>[JsonRequired]</c> or <c>[Required]</c>.</summary>
    public bool Required { get; init; }

    /// <summary>Its type.</summary>
    public required ApiSchema Schema { get; init; }
}
