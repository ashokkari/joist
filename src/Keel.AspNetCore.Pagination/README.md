# Keel.AspNetCore.Pagination

ASP.NET Core integration for [Keel.Pagination](https://www.nuget.org/packages/Keel.Pagination): keyset pagination with query-string binding, page-size limits and 400 ProblemDetails for bad cursors.

```bash
dotnet add package Keel.AspNetCore.Pagination
```

```csharp
using Keel.AspNetCore.Pagination;
using Keel.Pagination;

builder.Services.AddKeelPagination(o => { o.DefaultLimit = 25; o.MaxLimit = 200; });

app.UseExceptionHandler();

// GET /orders?limit=25&cursor=...
app.MapGet("/orders", (CursorPageQuery page, AppDb db, CancellationToken ct) =>
    db.Orders.ToCursorPageAsync(o => o.CreatedAt, o => o.Id, page, SortDirection.Descending, ct));
```

Response:

```json
{ "items": [ ... ], "nextCursor": "WyIyMDI2LTAxLTAx...", "hasMore": true }
```

- `CursorPageQuery` binds `cursor` and `limit` (names configurable). `limit` is clamped to `MaxLimit`, and a missing or invalid limit uses `DefaultLimit`.
- A malformed or mismatched cursor becomes a `400` ProblemDetails titled "Invalid cursor". This works with or without `Keel.AspNetCore.Problems`, in any registration order.

Part of [Keel](https://github.com/ashokkari/keel). MIT license.
