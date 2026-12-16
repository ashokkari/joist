# Keel.AspNetCore

All of Keel for ASP.NET Core Minimal APIs in one package. Installing it installs:

| Package | What it does |
|---|---|
| [Keel.AspNetCore.Idempotency](https://www.nuget.org/packages/Keel.AspNetCore.Idempotency) | A retried `POST` with the same `Idempotency-Key` runs once and gets the stored response. |
| [Keel.AspNetCore.Problems](https://www.nuget.org/packages/Keel.AspNetCore.Problems) | Maps exceptions to ProblemDetails, one line per type, with `traceId` and nothing internal leaked. |
| [Keel.AspNetCore.Pagination](https://www.nuget.org/packages/Keel.AspNetCore.Pagination) | Fast, stable cursor paging for `IQueryable` and EF Core, bound from `?cursor=&limit=`. |
| [Keel.Pagination](https://www.nuget.org/packages/Keel.Pagination) | The paging core used by the package above. |

Targets .NET 8, 9, 10 and 11. If you only need one feature, install that package instead.

```bash
dotnet add package Keel.AspNetCore
```

## Usage, with defaults

```csharp
using Keel.AspNetCore.Pagination;
using Keel.Pagination;

builder.Services.AddKeel();   // ProblemDetails mapping, idempotency (in-memory store), pagination

var app = builder.Build();
app.UseKeel();                // UseExceptionHandler() + UseKeelIdempotency()

app.MapGet("/orders", (CursorPageQuery page, AppDb db, CancellationToken ct) =>
    db.Orders.ToCursorPageAsync(o => o.CreatedAt, o => o.Id, page, SortDirection.Descending, ct));

app.MapPost("/orders", CreateOrder).WithIdempotency(required: true);
```

## Usage, with options or authentication

`UseKeel()` adds idempotency right after the exception handler, which is before authentication. If your app signs users in, use the separate calls so idempotency keys are scoped per user:

```csharp
builder.Services
    .AddKeelProblemDetails(o => o.Map<OrderNotFoundException>(404))
    .AddKeelIdempotency(o => o.Expiration = TimeSpan.FromHours(6))
    .AddKeelPagination(o => o.MaxLimit = 50);

var app = builder.Build();
app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.UseKeelIdempotency();
```

The individual packages' READMEs explain every option.

Part of [Keel](https://github.com/ashokkari/keel). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/keel/issues).
