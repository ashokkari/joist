using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.ApiContracts.Internal;

/// <summary>Builds an <see cref="ApiContract"/> from the API explorer.</summary>
internal static partial class ContractReader
{
    public static ApiContract Read(IServiceProvider services, Func<ApiDescription, bool>? include)
    {
        var provider = services.GetService<IApiDescriptionGroupCollectionProvider>()
            ?? throw new InvalidOperationException(
                "The ASP.NET Core API explorer isn't registered. Call builder.Services.AddEndpointsApiExplorer() " +
                "(AddOpenApi() and AddSwaggerGen() also register it) so Joist can read the app's endpoints.");

        var contract = new ApiContract();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        SchemaGenerator? minimal = null;
        SchemaGenerator? mvc = null;

        var endpoints = new Dictionary<string, ApiEndpoint>(StringComparer.Ordinal);
        foreach (var description in provider.ApiDescriptionGroups.Items.SelectMany(g => g.Items))
        {
            if (include is not null && !include(description))
            {
                continue;
            }

            var schemas = description.ActionDescriptor is ControllerActionDescriptor
                ? mvc ??= new SchemaGenerator(MvcJsonOptions(services), contract.Schemas, usedNames)
                : minimal ??= new SchemaGenerator(MinimalJsonOptions(services), contract.Schemas, usedNames);

            var endpoint = ReadEndpoint(description, schemas);
            endpoints.TryAdd(endpoint.ToString(), endpoint);
        }

        contract.Endpoints.AddRange(endpoints.Values
            .OrderBy(e => e.Route, StringComparer.Ordinal)
            .ThenBy(e => e.Method, StringComparer.Ordinal));
        return contract;
    }

    private static ApiEndpoint ReadEndpoint(ApiDescription description, SchemaGenerator schemas)
    {
        var parameters = new List<ApiParameter>();
        ApiRequestBody? body = null;
        foreach (var parameter in description.ParameterDescriptions)
        {
            var location = Location(parameter.Source);
            if (location is null)
            {
                continue;
            }

            var type = parameter.Type ?? typeof(string);
            if (location == "body")
            {
                body ??= new ApiRequestBody { Required = parameter.IsRequired, Schema = schemas.For(type, nullable: false) };
                continue;
            }

            var underlying = Nullable.GetUnderlyingType(type);
            parameters.Add(new ApiParameter
            {
                Name = parameter.Name,
                In = location,
                Required = location == "path" || parameter.IsRequired,
                Schema = schemas.For(underlying ?? type, nullable: underlying is not null),
            });
        }

        var responses = description.SupportedResponseTypes
            .Where(r => !r.IsDefaultResponse)
            .GroupBy(r => r.StatusCode)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var type = g.Select(r => r.Type).FirstOrDefault(t => t is not null && t != typeof(void));
                return new ApiResponse { StatusCode = g.Key, Schema = type is null ? null : schemas.For(type, nullable: false) };
            })
            .ToList();

        return new ApiEndpoint
        {
            Method = (description.HttpMethod ?? "ANY").ToUpperInvariant(),
            Route = NormalizeRoute(description.RelativePath),
            // Path parameters keep their route order; the others are sorted so files diff cleanly.
            Parameters = parameters
                .OrderBy(p => p.In == "path" ? 0 : 1)
                .ThenBy(p => p.In == "path" ? string.Empty : p.In, StringComparer.Ordinal)
                .ThenBy(p => p.In == "path" ? string.Empty : p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            RequestBody = body,
            Responses = responses,
        };
    }

    private static string? Location(BindingSource? source)
    {
        if (source is null)
        {
            return "query";
        }

        if (source == BindingSource.Body)
        {
            return "body";
        }

        if (source == BindingSource.Path)
        {
            return "path";
        }

        if (source == BindingSource.Header)
        {
            return "header";
        }

        if (source == BindingSource.Form || source == BindingSource.FormFile)
        {
            return "form";
        }

        if (source == BindingSource.Services || source == BindingSource.Special)
        {
            return null;
        }

        return source.IsFromRequest ? "query" : null;
    }

    internal static string NormalizeRoute(string? relativePath)
    {
        var path = relativePath ?? string.Empty;
        var query = path.IndexOf('?');
        if (query >= 0)
        {
            path = path[..query];
        }

        // {id:int} and {id=5} and {**rest} describe the same URL to a client as {id} and {rest}.
        path = RouteParameter().Replace(path, m => "{" + m.Groups["name"].Value + "}");
        return "/" + path.Trim('/');
    }

    internal static string MatchKey(ApiEndpoint endpoint) =>
        endpoint.Method + " " + RouteParameter().Replace(endpoint.Route, "{}").ToLowerInvariant();

    [GeneratedRegex(@"\{\**(?<name>[^}:=?]+)[^}]*\}")]
    private static partial Regex RouteParameter();

    private static JsonSerializerOptions MinimalJsonOptions(IServiceProvider services) =>
        services.GetService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value.SerializerOptions
        ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);

    private static JsonSerializerOptions MvcJsonOptions(IServiceProvider services) =>
        services.GetService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>()?.Value.JsonSerializerOptions
        ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);
}
