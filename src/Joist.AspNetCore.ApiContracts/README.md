# Joist.AspNetCore.ApiContracts

Catch breaking API changes in a unit test, before they reach your clients.

Renaming a property, adding a required field or changing a status code compiles, passes your tests and deploys, and then breaks every client that relied on the old shape. This package reads your ASP.NET Core app's contract (endpoints, parameters, request and response JSON), compares it with a baseline file committed to your repository, and fails the test with an explanation when a change would break clients.

It works for Minimal APIs and controllers, with no OpenAPI document or extra tool to run. It targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.AspNetCore.ApiContracts
```

## Example

The next release of an orders API changes `id` from `int` to `long`, sends `status` as a string instead of a number, removes `customerEmail`, adds a required `tenant` query parameter, returns `200` instead of `201` and removes `DELETE /orders/{id}`. It all compiles and every test passes. The contract test fails instead, with this message:

![Test failure: 9 breaking changes listed per endpoint, including a removed endpoint, a new required parameter, removed properties, int64 ids and a status code that is no longer returned; 1 potentially breaking and 3 safe changes](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/api-contracts.png)

Real output for those changes. Clients such as mobile apps that can't all be updated at once, partner integrations and generated SDKs keep working, because the breaking change is caught in the pull request instead of in their error logs.

## Usage

Add one test to your API's test project:

```csharp
using Joist.AspNetCore.ApiContracts;
using Microsoft.AspNetCore.Mvc.Testing;

public class ApiContractTests
{
    [Fact]
    public void Api_has_no_breaking_changes()
    {
        using var factory = new WebApplicationFactory<Program>();

        var contract = ApiContract.FromServices(factory.Services);

        ApiContractVerifier.Verify(contract, "api-contract.json");
    }
}
```

The app must register the API explorer with `builder.Services.AddEndpointsApiExplorer()`; `AddOpenApi()` and `AddSwaggerGen()` also register it. With top-level statements, make `Program` visible to the test by adding `public partial class Program;` at the end of `Program.cs`.

The first run writes `api-contract.json` next to the test file. Commit it. From then on, the test fails when a change would break clients:

```text
The API has changes that break existing clients.

7 breaking, 2 potentially breaking, 4 safe.

BREAKING
  DELETE /orders/{id}
    Endpoint was removed.
  GET /customers/{id}
    response 200: email: Property was removed.
    response 200: name: Property was removed.
  GET /orders
    query parameter 'tenant': Required parameter was added.
    response 200[]: id: Can now exceed the int32 range (int64).
  POST /orders
    request body: currency: Required property was added.
    response 201: Status 201 is no longer returned. Clients that check for it will fail.

POTENTIALLY BREAKING
  GET /customers/{id}
    response 200: status: Value added: "Closed". Clients that switch over every value may not handle it.
...
```

The current contract is also written next to the baseline as `api-contract.received.json`, so you can diff the two.

- **Safe changes** (new endpoints, new optional parameters, new response properties) pass, and are written into the baseline. Commit it, so removing them later is caught too.
- **A breaking change you intend**, such as for a new major version: run the tests once with `JOIST_API_CONTRACT_ACCEPT=1`, then commit the updated baseline.
- To also fail on potentially breaking changes, pass `new ApiContractVerifyOptions { FailOnPotentiallyBreaking = true }`.

## What counts as breaking

Requests and responses are judged in opposite directions. A request may accept more than before, but not less. A response may promise less than before, but not more.

| Change | Request | Response |
|---|---|---|
| Endpoint removed | Breaking | |
| Property or parameter removed | Potentially breaking (ignored if sent) | Breaking |
| Required property or parameter added | Breaking | |
| Optional property or parameter added | Safe | Safe |
| Optional becomes required | Breaking | |
| Becomes nullable | Safe | Breaking |
| Type changes, such as string to number | Breaking | Breaking |
| int32 to int64 | Safe | Breaking |
| Enum value added | Safe | Potentially breaking |
| Enum value removed | Breaking | Safe |
| Success status code removed (such as 201 to 202) | | Breaking |

Names and types are read the way System.Text.Json writes them, using your app's JSON options: property naming policy, `[JsonPropertyName]`, enums as strings or numbers. Types are compared by shape, so renaming a .NET class or a route parameter is not a change. Required properties are those marked C# `required`, `[JsonRequired]` or `[Required]`.

## Good to know

- An endpoint that returns `IResult` (such as `Results.Ok(x)`) has no response type for the API explorer to read. Return `TypedResults` (such as `Ok<Order>`) or add `.Produces<Order>()` to get its response checked.
- Types with a custom `JsonConverter` are treated as "anything", since their JSON shape can't be read. Polymorphic subtypes are compared as their base type.
- To leave endpoints out, filter them: `ApiContract.FromServices(services, d => d.RelativePath?.StartsWith("internal") != true)`.
- If your contract differs between target frameworks, use one baseline per framework, such as `$"api-contract.net{Environment.Version.Major}.json"`.
- To compare against a contract file in CI without the verifier, use `ApiCompatibilityReport.Compare(baseline, current)`. Its `ToMarkdown()` output suits a pull request comment or a GitHub Actions job summary.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
