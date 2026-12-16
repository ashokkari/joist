using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Joist.AspNetCore.ApiContracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests;

public sealed class ApiContractTests
{
    // Version 1 of a small API.
    private static class V1
    {
        public sealed record Customer(int Id, string Name, string Email, CustomerStatus Status);

        [JsonConverter(typeof(JsonStringEnumConverter<CustomerStatus>))]
        public enum CustomerStatus { Active, Suspended }

        public sealed record CreateOrder(int CustomerId, decimal Total, string? Note);

        public sealed record Order(int Id, decimal Total, DateTimeOffset CreatedAt);

        public sealed record Category(string Name, List<Category> Children);

        public static void Map(WebApplication app)
        {
            app.MapGet("/customers/{id:int}", Results<Ok<Customer>, NotFound> (int id) => TypedResults.NotFound());
            app.MapPost("/orders", Created<Order> (CreateOrder order) => TypedResults.Created("/orders/1", new Order(1, order.Total, DateTimeOffset.UtcNow)));
            app.MapGet("/orders", (int? page) => Array.Empty<Order>());
            app.MapDelete("/orders/{id}", NoContent (int id) => TypedResults.NoContent());
            app.MapGet("/categories", () => new List<Category>());
        }
    }

    // Version 2: renames, removals, a new required input, a wider id, a new enum value, and some safe additions.
    private static class V2
    {
        public sealed record Customer(int Id, string FullName, string? Phone, CustomerStatus Status);

        [JsonConverter(typeof(JsonStringEnumConverter<CustomerStatus>))]
        public enum CustomerStatus { Active, Suspended, Closed }

        public sealed record CreateOrder(int CustomerId, decimal Total, string? Note)
        {
            public required string Currency { get; init; }
        }

        public sealed record Order(long Id, decimal Total, DateTimeOffset CreatedAt);

        public sealed record Category(string Name, List<Category> Children, string? Icon);

        public sealed record Product(int Id, string Name);

        public static void Map(WebApplication app)
        {
            app.MapGet("/customers/{customerId:int}", Results<Ok<Customer>, NotFound> (int customerId) => TypedResults.NotFound());
            app.MapPost("/orders", Accepted<Order> (CreateOrder order) => TypedResults.Accepted("/orders/1", new Order(1, order.Total, DateTimeOffset.UtcNow)));
            app.MapGet("/orders", (string tenant, int? page) => Array.Empty<Order>());
            app.MapGet("/categories", () => new List<Category>());
            app.MapGet("/products", () => Array.Empty<Product>());
        }
    }

    private static async Task<ApiContract> ContractOf(Action<WebApplication> map)
    {
        await using var app = await TestApp.StartAsync(s => s.AddEndpointsApiExplorer(), map);
        return ApiContract.FromServices(app.Services);
    }

    private static void AssertChange(ApiCompatibilityReport report, ApiChangeSeverity severity, string endpoint, string location, string? text = null) =>
        Assert.True(
            report.Changes.Any(c => c.Severity == severity && c.Endpoint == endpoint && c.Location == location && (text is null || c.Description.Contains(text, StringComparison.Ordinal))),
            $"Expected a {severity} change at '{endpoint} {location}'{(text is null ? string.Empty : $" containing '{text}'")}. Report:\n{report}");

    [Fact]
    public async Task Reads_endpoints_parameters_bodies_and_responses()
    {
        var contract = await ContractOf(V1.Map);

        // Sorted by route, then method; {id:int} is written as {id}.
        Assert.Equal(
            ["GET /categories", "GET /customers/{id}", "GET /orders", "POST /orders", "DELETE /orders/{id}"],
            contract.Endpoints.Select(e => e.ToString()));

        var getCustomer = contract.Endpoints.Single(e => e.ToString() == "GET /customers/{id}");
        Assert.Equal([200, 404], getCustomer.Responses.Select(r => r.StatusCode));
        var customer = contract.Schemas[getCustomer.Responses[0].Schema!.Ref!];
        Assert.Equal(["email", "id", "name", "status"], customer.Properties.Keys);
        Assert.Equal(["\"Active\"", "\"Suspended\""], customer.Properties["status"].Schema.Enum!);
        Assert.Equal("int32", customer.Properties["id"].Schema.Format);

        var postOrder = contract.Endpoints.Single(e => e.ToString() == "POST /orders");
        var body = contract.Schemas[postOrder.RequestBody!.Schema.Ref!];
        Assert.True(body.Properties["note"].Schema.Nullable);
        Assert.False(body.Properties["total"].Schema.Nullable);

        var page = Assert.Single(contract.Endpoints.Single(e => e.ToString() == "GET /orders").Parameters);
        Assert.Equal(("page", "query", false, true), (page.Name, page.In, page.Required, page.Schema.Nullable));
    }

    [Fact]
    public async Task Finds_breaking_potentially_breaking_and_safe_changes()
    {
        var report = ApiCompatibilityReport.Compare(await ContractOf(V1.Map), await ContractOf(V2.Map));

        // Breaking
        AssertChange(report, ApiChangeSeverity.Breaking, "DELETE /orders/{id}", "", "Endpoint was removed");
        AssertChange(report, ApiChangeSeverity.Breaking, "GET /customers/{id}", "response 200: email", "removed");
        AssertChange(report, ApiChangeSeverity.Breaking, "GET /customers/{id}", "response 200: name", "removed");
        AssertChange(report, ApiChangeSeverity.Breaking, "POST /orders", "request body: currency", "Required property was added");
        AssertChange(report, ApiChangeSeverity.Breaking, "POST /orders", "response 201", "no longer returned");
        AssertChange(report, ApiChangeSeverity.Breaking, "GET /orders", "query parameter 'tenant'", "Required parameter was added");
        AssertChange(report, ApiChangeSeverity.Breaking, "GET /orders", "response 200[]: id", "int32");

        // Potentially breaking
        AssertChange(report, ApiChangeSeverity.PotentiallyBreaking, "GET /customers/{id}", "response 200: status", "\"Closed\"");
        AssertChange(report, ApiChangeSeverity.PotentiallyBreaking, "POST /orders", "response 202", "New success status");

        // Safe
        AssertChange(report, ApiChangeSeverity.Safe, "GET /products", "", "Endpoint was added");
        AssertChange(report, ApiChangeSeverity.Safe, "GET /customers/{id}", "response 200: phone", "Property was added");
        AssertChange(report, ApiChangeSeverity.Safe, "GET /categories", "response 200[]: icon", "Property was added");

        // Renaming a route parameter or a .NET type doesn't change anything for clients.
        Assert.DoesNotContain(report.Changes, c => c.Location.StartsWith("path parameter", StringComparison.Ordinal));
        Assert.True(report.HasBreakingChanges);
    }

    [Fact]
    public async Task Same_api_has_no_changes()
    {
        var report = ApiCompatibilityReport.Compare(await ContractOf(V1.Map), await ContractOf(V1.Map));

        Assert.True(report.IsEmpty, report.ToString());
        Assert.Equal("No changes.", report.ToString());
    }

    [Fact]
    public async Task Contract_survives_a_round_trip_through_json()
    {
        var contract = await ContractOf(V2.Map);

        var json = contract.ToJson();
        var report = ApiCompatibilityReport.Compare(ApiContract.FromJson(json), contract);

        Assert.True(report.IsEmpty, report.ToString());
        Assert.Equal(json, ApiContract.FromJson(json).ToJson());
    }

    [Fact]
    public void Request_and_response_changes_are_judged_in_opposite_directions()
    {
        static ApiContract With(ApiSchema schema) => new()
        {
            Endpoints =
            [
                new ApiEndpoint
                {
                    Method = "POST",
                    Route = "/x",
                    RequestBody = new ApiRequestBody { Required = true, Schema = schema },
                    Responses = [new ApiResponse { StatusCode = 200, Schema = schema }],
                },
            ],
        };

        var report = ApiCompatibilityReport.Compare(
            With(new ApiSchema { Type = "integer", Format = "int32" }),
            With(new ApiSchema { Type = "integer", Format = "int64", Nullable = true }));

        AssertChange(report, ApiChangeSeverity.Safe, "POST /x", "request body", "int32 to int64");
        AssertChange(report, ApiChangeSeverity.Breaking, "POST /x", "response 200", "exceed the int32 range");
        AssertChange(report, ApiChangeSeverity.Breaking, "POST /x", "response 200", "Can now be null");
        Assert.DoesNotContain(report.Changes, c => c.Location == "request body" && c.Severity != ApiChangeSeverity.Safe);
    }

    [Fact]
    public async Task Verify_creates_the_baseline_then_fails_on_breaking_changes()
    {
        var folder = Directory.CreateTempSubdirectory("joist-contract-");
        try
        {
            var baseline = Path.Combine(folder.FullName, "api-contract.json");
            var v1 = await ContractOf(V1.Map);
            var v2 = await ContractOf(V2.Map);

            var created = ApiContractVerifier.Verify(v1, baseline);
            Assert.True(created.BaselineWritten);
            Assert.True(File.Exists(baseline));

            var ex = Assert.Throws<ApiContractBreakingChangeException>(() => ApiContractVerifier.Verify(v2, baseline));
            Assert.Contains("DELETE /orders/{id}", ex.Message);
            Assert.Contains("JOIST_API_CONTRACT_ACCEPT=1", ex.Message);
            Assert.Equal(Path.Combine(folder.FullName, "api-contract.received.json"), ex.ReceivedPath);
            Assert.True(File.Exists(ex.ReceivedPath));
            Assert.Equal(v1.ToJson(), ApiContract.Load(baseline).ToJson());

            var accepted = ApiContractVerifier.Verify(v2, baseline, new ApiContractVerifyOptions { AcceptChanges = true });
            Assert.True(accepted.BaselineWritten);
            Assert.False(File.Exists(ex.ReceivedPath));
            Assert.Equal(v2.ToJson(), ApiContract.Load(baseline).ToJson());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Verify_passes_and_records_safe_changes()
    {
        var folder = Directory.CreateTempSubdirectory("joist-contract-");
        try
        {
            var baseline = Path.Combine(folder.FullName, "api-contract.json");
            ApiContractVerifier.Verify(await ContractOf(app => app.MapGet("/a", () => "a")), baseline);

            var withMore = await ContractOf(app =>
            {
                app.MapGet("/a", () => "a");
                app.MapGet("/b", () => "b");
            });
            var result = ApiContractVerifier.Verify(withMore, baseline);

            Assert.True(result.BaselineWritten);
            Assert.Single(result.Report.Changes);
            Assert.Equal(2, ApiContract.Load(baseline).Endpoints.Count);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Reads_controllers_too()
    {
        await using var app = await TestApp.StartAsync(
            s => s.AddControllers().AddApplicationPart(typeof(WidgetsController).Assembly),
            a => a.MapControllers());

        var contract = ApiContract.FromServices(app.Services);

        var get = Assert.Single(contract.Endpoints, e => e.ToString() == "GET /api/widgets/{id}");
        Assert.Contains(get.Responses, r => r.StatusCode == 200 && r.Schema?.Ref == "Widget");
        var post = Assert.Single(contract.Endpoints, e => e.ToString() == "POST /api/widgets");
        Assert.True(contract.Schemas[post.RequestBody!.Schema.Ref!].Properties["name"].Required);
    }

    [Fact]
    public async Task Missing_api_explorer_is_explained()
    {
        await using var app = await TestApp.StartAsync(_ => { }, a => a.MapGet("/", () => "x"));

        var ex = Assert.Throws<InvalidOperationException>(() => ApiContract.FromServices(app.Services));
        Assert.Contains("AddEndpointsApiExplorer", ex.Message);
    }
}

public sealed class Widget
{
    public int Id { get; set; }

    [Required]
    public string Name { get; set; } = "";
}

[ApiController]
[Route("api/widgets")]
public sealed class WidgetsController : ControllerBase
{
    [HttpGet("{id:int}")]
    public ActionResult<Widget> Get(int id) => new Widget { Id = id };

    [HttpPost]
    public IActionResult Create(Widget widget) => Ok();
}
