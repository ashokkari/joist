# Keel.AspNetCore

All of [Keel](https://github.com/ashokkari/keel) for ASP.NET Core Minimal APIs in one package:

- **Idempotency keys** ([Keel.AspNetCore.Idempotency](https://www.nuget.org/packages/Keel.AspNetCore.Idempotency)): retried POSTs run once and get the stored response.
- **Exception → ProblemDetails** ([Keel.AspNetCore.Problems](https://www.nuget.org/packages/Keel.AspNetCore.Problems)): one line per exception type, with `traceId` included and nothing leaked.
- **Cursor pagination** ([Keel.AspNetCore.Pagination](https://www.nuget.org/packages/Keel.AspNetCore.Pagination)): fast, stable keyset paging for `IQueryable` and EF Core.

```bash
dotnet add package Keel.AspNetCore
```

```csharp
using Keel.AspNetCore.Pagination;
using Keel.Pagination;

builder.Services.AddKeel();

app.UseKeel();   // UseExceptionHandler() + UseKeelIdempotency()

app.MapGet("/orders", (CursorPageQuery page, AppDb db, CancellationToken ct) =>
    db.Orders.ToCursorPageAsync(o => o.CreatedAt, o => o.Id, page, SortDirection.Descending, ct));

app.MapPost("/orders", CreateOrder).WithIdempotency(required: true);
```

To configure a feature, call its `AddKeel*` method with options. If you only need one feature, install that package instead.

MIT license.
