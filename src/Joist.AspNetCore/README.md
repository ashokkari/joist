# Joist.AspNetCore

All of Joist for ASP.NET Core Minimal APIs in one package. Installing it installs:

| Package | What it does |
|---|---|
| [Joist.AspNetCore.Idempotency](https://www.nuget.org/packages/Joist.AspNetCore.Idempotency) | A retried `POST` with the same `Idempotency-Key` runs once and gets the stored response. |
| [Joist.AspNetCore.Problems](https://www.nuget.org/packages/Joist.AspNetCore.Problems) | Maps exceptions to ProblemDetails, one line per type, with `traceId` and nothing internal leaked. |
| [Joist.AspNetCore.Pagination](https://www.nuget.org/packages/Joist.AspNetCore.Pagination) | Fast, stable cursor paging for `IQueryable` and EF Core, bound from `?cursor=&limit=`. |
| [Joist.Pagination](https://www.nuget.org/packages/Joist.Pagination) | The paging core used by the package above. |

Targets .NET 8, 9, 10 and 11. If you only need one feature, install that package instead.

```bash
dotnet add package Joist.AspNetCore
```

## Example

An online shop's API: payments that must not be charged twice, errors that clients can parse, and product lists that page quickly. `AddJoist()` and `UseJoist()` give all three. This is a retried payment, from a sample app that uses this package:

![Terminal: the first POST /payments returns 201, the retry replays the same 201 with Idempotent-Replayed: true, the same key with a different amount returns 422, and the server log shows one charge](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/idempotency.png)

Each package's page shows its own example: [error responses](https://www.nuget.org/packages/Joist.AspNetCore.Problems), [paging an API](https://www.nuget.org/packages/Joist.AspNetCore.Pagination) and [why cursors beat `Skip`/`Take`](https://www.nuget.org/packages/Joist.Pagination).

## Usage, with defaults

```csharp
using Joist.AspNetCore.Pagination;
using Joist.Pagination;

builder.Services.AddJoist();   // ProblemDetails mapping, idempotency (in-memory store), pagination

var app = builder.Build();
app.UseJoist();                // UseExceptionHandler() + UseJoistIdempotency()

app.MapGet("/orders", (CursorPageQuery page, AppDb db, CancellationToken ct) =>
    db.Orders.ToCursorPageAsync(o => o.CreatedAt, o => o.Id, page, SortDirection.Descending, ct));

app.MapPost("/orders", CreateOrder).WithIdempotency(required: true);
```

## Usage, with options or authentication

`UseJoist()` adds idempotency right after the exception handler, which is before authentication. If your app signs users in, use the separate calls so idempotency keys are scoped per user:

```csharp
builder.Services
    .AddJoistProblemDetails(o => o.Map<OrderNotFoundException>(404))
    .AddJoistIdempotency(o => o.Expiration = TimeSpan.FromHours(6))
    .AddJoistPagination(o => o.MaxLimit = 50);

var app = builder.Build();
app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.UseJoistIdempotency();
```

The individual packages' READMEs explain every option.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
