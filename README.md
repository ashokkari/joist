# Keel

**The missing pieces for ASP.NET Core Minimal APIs**, as small packages you can install one at a time.

| Package | What it solves |
|---|---|
| [`Keel.AspNetCore.Idempotency`](src/Keel.AspNetCore.Idempotency) | A client retries a `POST` after a timeout and you charge the card twice. Runs the request once per `Idempotency-Key` and replays the stored response to retries. |
| [`Keel.AspNetCore.Problems`](src/Keel.AspNetCore.Problems) | Map exception types to RFC 9457 ProblemDetails with one line each, with `traceId` included and nothing leaked from unmapped errors. |
| [`Keel.Pagination`](src/Keel.Pagination) | `Skip/Take` slows down on deep pages and skips or repeats rows when data changes. Keyset (cursor) pagination for any `IQueryable`, including EF Core. No ASP.NET Core dependency. |
| [`Keel.AspNetCore.Pagination`](src/Keel.AspNetCore.Pagination) | Binds `?cursor=&limit=` in Minimal APIs, caps page size, and turns bad cursors into 400s. Includes `Keel.Pagination`. |
| [`Keel.AspNetCore`](src/Keel.AspNetCore) | All of the above, set up with `AddKeel()` and `UseKeel()`. |

Every package targets .NET 8, 9, 10 and 11 and depends on nothing beyond .NET and ASP.NET Core. All packages share one version number and are released together.

## Quick start (everything)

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
  Keel.AspNetCore/               all-in-one package
tests/Keel.Tests/                tests for all packages, run on .NET 8, 9, 10 and 11
samples/Keel.Sample/             runnable app + requests.http
```

## Building

```bash
dotnet test
dotnet pack -c Release -o artifacts
```

## Releasing

Push a tag such as `v0.2.0`. GitHub Actions builds, tests on every target framework, packs all five packages with that version and publishes them to nuget.org using trusted publishing, so no API key is stored in the repository.

## License

MIT
