<img src="icon.png" width="64" alt="" align="right">

# Keel

**Small packages for the parts of ASP.NET Core and .NET AI apps that every team ends up writing themselves.** Install only the ones you need.

| Package | What it solves |
|---|---|
| [`Keel.AspNetCore.Idempotency`](src/Keel.AspNetCore.Idempotency) [![NuGet](https://img.shields.io/nuget/v/Keel.AspNetCore.Idempotency)](https://www.nuget.org/packages/Keel.AspNetCore.Idempotency) | A client retries a `POST` after a timeout and you charge the card twice. Runs the request once per `Idempotency-Key` and replays the stored response to retries. |
| [`Keel.AspNetCore.Problems`](src/Keel.AspNetCore.Problems) [![NuGet](https://img.shields.io/nuget/v/Keel.AspNetCore.Problems)](https://www.nuget.org/packages/Keel.AspNetCore.Problems) | Map exception types to RFC 9457 ProblemDetails with one line each, with `traceId` included and nothing leaked from unmapped errors. |
| [`Keel.Pagination`](src/Keel.Pagination) [![NuGet](https://img.shields.io/nuget/v/Keel.Pagination)](https://www.nuget.org/packages/Keel.Pagination) | `Skip/Take` slows down on deep pages and skips or repeats rows when data changes. Keyset (cursor) pagination for any `IQueryable`, including EF Core. No ASP.NET Core dependency. |
| [`Keel.AspNetCore.Pagination`](src/Keel.AspNetCore.Pagination) [![NuGet](https://img.shields.io/nuget/v/Keel.AspNetCore.Pagination)](https://www.nuget.org/packages/Keel.AspNetCore.Pagination) | Binds `?cursor=&limit=` in Minimal APIs, caps page size, and turns bad cursors into 400s. Includes `Keel.Pagination`. |
| [`Keel.AspNetCore`](src/Keel.AspNetCore) [![NuGet](https://img.shields.io/nuget/v/Keel.AspNetCore)](https://www.nuget.org/packages/Keel.AspNetCore) | The four packages above, set up with `AddKeel()` and `UseKeel()`. |
| [`Keel.AI.Budgets`](src/Keel.AI.Budgets) [![NuGet](https://img.shields.io/nuget/v/Keel.AI.Budgets)](https://www.nuget.org/packages/Keel.AI.Budgets) | One tenant or a looping agent runs up your AI bill. Per-tenant and per-user budgets for any Microsoft.Extensions.AI chat client that hold under concurrent calls, cost per request and feature, cheaper-model fallback. |
| [`Keel.AspNetCore.ApiContracts`](src/Keel.AspNetCore.ApiContracts) [![NuGet](https://img.shields.io/nuget/v/Keel.AspNetCore.ApiContracts)](https://www.nuget.org/packages/Keel.AspNetCore.ApiContracts) | A renamed property passes every test and breaks every client. One unit test compares your API with a committed baseline and explains what would break. |

Every package targets .NET 8, 9, 10 and 11. They depend only on .NET and ASP.NET Core, except `Keel.AI.Budgets`, which builds on Microsoft.Extensions.AI. All packages share one version number and are released together; see the [changelog](CHANGELOG.md).

## Quick start (ASP.NET Core essentials)

```bash
dotnet add package Keel.AspNetCore
```

```csharp
using Keel.AspNetCore.Pagination;
using Keel.Pagination;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddKeel();

var app = builder.Build();
app.UseKeel();

app.MapGet("/orders", (CursorPageQuery page, AppDb db, CancellationToken ct) =>
    db.Orders.ToCursorPageAsync(o => o.CreatedAt, o => o.Id, page, SortDirection.Descending, ct));

app.MapPost("/orders", async (CreateOrder req, AppDb db) => { /* ... */ })
   .WithIdempotency(required: true);

app.Run();
```

Each package's README covers its options in detail. The packages work in any combination and any registration order.

## Repository layout

```
src/
  Keel.Pagination/               core keyset pagination (no ASP.NET Core)
  Keel.AspNetCore.Pagination/    Minimal API binding + 400 on bad cursors
  Keel.AspNetCore.Idempotency/   idempotency-key middleware and stores
  Keel.AspNetCore.Problems/      exception → ProblemDetails mapping
  Keel.AspNetCore/               all-in-one package for the four above
  Keel.AI.Budgets/               AI cost budgets for Microsoft.Extensions.AI
  Keel.AspNetCore.ApiContracts/  breaking-change detection for APIs
tests/Keel.Tests/                tests for all packages, run on .NET 8, 9, 10 and 11
samples/Keel.Sample/             runnable app + requests.http
```

## Building

```bash
dotnet test
dotnet pack -c Release -o artifacts
```

## Releasing

Add the release to [CHANGELOG.md](CHANGELOG.md) and `PackageReleaseNotes` in `src/Directory.Build.props`, then push a tag such as `v0.3.0`. GitHub Actions builds, tests on every target framework, packs every package with that version and publishes them to nuget.org using trusted publishing, so no API key is stored in the repository.

## Contributing and security

Issues and pull requests are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md). Report vulnerabilities privately, as described in [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE)
