# Keel.Pagination

Keyset (cursor) pagination for any `IQueryable<T>`, including EF Core.

`Skip/Take` gets slower on every page and skips or repeats rows when data changes between requests. Keyset pagination asks for "rows after this key", which stays fast on deep pages and stays correct while data changes. This package has no ASP.NET Core dependency, so it works in APIs, Blazor, workers and console apps. For Minimal API binding, install `Keel.AspNetCore.Pagination`.

```bash
dotnet add package Keel.Pagination
```

```csharp
using Keel.Pagination;

var request = CursorPageRequest.Create(cursor, limit, defaultLimit: 20, maxLimit: 100);

// Unique key
var page = await db.Products.ToCursorPageAsync(p => p.Id, request);

// Non-unique sort column + unique tie-breaker (always do this for dates, names, prices)
var page = await db.Orders
    .Where(o => o.CustomerId == customerId)
    .ToCursorPageAsync(o => o.CreatedAt, o => o.Id, request, SortDirection.Descending, ct);

return page.Map(o => new OrderDto(o.Id, o.Total));   // project after paging
```

The result is `CursorPage<T>(Items, NextCursor, HasMore)`. Pass `NextCursor` back to get the next page; it is null on the last page.

- One query per page (fetches `limit + 1` rows), no `COUNT(*)`.
- EF Core queries run asynchronously, and cursor values are sent as SQL parameters.
- Supported key types: integers, `decimal`, `double`, `string`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, enums.
- A malformed cursor, or one made for a different query, throws `InvalidCursorException`. It comes from the client, so report it as a 400.
- Add a database index on `(sortColumn, tieBreaker)`.

Part of [Keel](https://github.com/ashokkari/keel). MIT license.
