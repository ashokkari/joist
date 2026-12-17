# Joist.AspNetCore.Pagination

Cursor (keyset) pagination for ASP.NET Core Minimal APIs. It reads `?cursor=&limit=` from the query string, caps the page size, and turns a bad cursor into a `400` ProblemDetails.

It builds on [Joist.Pagination](https://www.nuget.org/packages/Joist.Pagination), which is installed with it, and targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.AspNetCore.Pagination
```

## Example

A public `GET /products` endpoint for a mobile catalogue with infinite scroll. The endpoint is one line, the client follows `nextCursor` until `hasMore` is false, and a tampered or truncated cursor is the client's error, not a server crash:

![Terminal: GET /products?limit=3 returns three items with nextCursor and hasMore true; following the cursor returns the next three; an invalid cursor returns 400 Invalid cursor](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/pagination-api.png)

Real output from a sample app backed by EF Core. The same endpoint shape works for activity feeds, admin tables, exports and any list that clients page through.

## Usage

```csharp
using Joist.AspNetCore.Pagination;
using Joist.Pagination;

builder.Services.AddJoistPagination(o =>
{
    o.DefaultLimit = 25;   // when the client sends no limit (default 20)
    o.MaxLimit = 200;      // larger limits are lowered to this (default 100)
});

var app = builder.Build();
app.UseExceptionHandler();   // needed for the 400 on bad cursors

// GET /orders?limit=25
// GET /orders?limit=25&cursor=WyIyMDI2LTAxLTAx...
app.MapGet("/orders", (CursorPageQuery page, AppDb db, CancellationToken ct) =>
    db.Orders.ToCursorPageAsync(o => o.CreatedAt, o => o.Id, page, SortDirection.Descending, ct));
```

Response:

```json
{ "items": [ ... ], "nextCursor": "WyIyMDI2LTAxLTAx...", "hasMore": true }
```

## How it behaves

- `CursorPageQuery` is a Minimal API parameter. Pass it straight to `ToCursorPageAsync`.
- `limit` is clamped to `1..MaxLimit`. A missing or non-numeric `limit` uses `DefaultLimit`.
- Rename the query parameters with `CursorParameterName` and `LimitParameterName`.
- A cursor that can't be decoded becomes a `400` ProblemDetails titled "Invalid cursor". This needs `app.UseExceptionHandler()`, and works with or without [Joist.AspNetCore.Problems](https://www.nuget.org/packages/Joist.AspNetCore.Problems), in any registration order.
- How paging, keys and tie-breakers work is described in the [Joist.Pagination](https://www.nuget.org/packages/Joist.Pagination) README.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
