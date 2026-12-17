# Joist.Pagination

Keyset (cursor) pagination for any `IQueryable<T>`, including EF Core.

`Skip/Take` gets slower on every page and skips or repeats rows when data changes between requests. Keyset pagination asks for "rows after this key", which stays fast on deep pages and stays correct while data changes.

This package has no ASP.NET Core dependency, so it works in APIs, Blazor, workers and console apps. For Minimal APIs, install [Joist.AspNetCore.Pagination](https://www.nuget.org/packages/Joist.AspNetCore.Pagination), which binds `?cursor=&limit=` for you.

Targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.Pagination
```

## Example

An orders table grows to a million rows. A grid, an infinite scroll or a sync job pages through it with `Skip` and `Take`. Every page gets slower, because the database still reads and discards all the rows before the offset. And when a row is deleted between two pages, the next page silently skips one:

![Terminal: on 1,000,000 rows Skip/Take takes 13.5 ms and ToCursorPageAsync 0.54 ms; after a row is deleted, Skip/Take page 2 misses order 4 while ToCursorPageAsync returns 4, 5, 6](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/pagination.png)

Real output from a console app using EF Core and SQLite on a laptop. Timings depend on the database and the data, but the pattern holds: `ToCursorPageAsync` uses an index seek (`WHERE Id > @Value`) instead of an `OFFSET`, so page 40,000 costs the same as page 1, and no row is skipped or repeated when data changes between requests.

## Usage

```csharp
using Joist.Pagination;

// cursor: null for the first page, then the NextCursor of the previous page.
// limit: null uses defaultLimit; values are clamped to 1..maxLimit.
var request = CursorPageRequest.Create(cursor, limit, defaultLimit: 20, maxLimit: 100);

// Sort by a unique key
CursorPage<Product> products = await db.Products.ToCursorPageAsync(p => p.Id, request);

// Sort by a non-unique column, plus a unique tie-breaker (do this for dates, names, prices)
CursorPage<Order> orders = await db.Orders
    .Where(o => o.CustomerId == customerId)
    .ToCursorPageAsync(o => o.CreatedAt, o => o.Id, request, SortDirection.Descending, ct);

// Project after paging: the keys must be on the queried type
CursorPage<OrderDto> result = orders.Map(o => new OrderDto(o.Id, o.Total));
```

The result is `CursorPage<T>(Items, NextCursor, HasMore)`. Pass `NextCursor` back as the cursor to get the next page; it is `null` on the last page.

## How it behaves

- `ToCursorPageAsync` applies the ordering itself (`key`, then `tieBreaker`, both in the given direction). Filter with `Where` first, and don't call `OrderBy` yourself.
- The key, or the key plus tie-breaker, must be unique. Otherwise rows with equal values can be skipped between pages.
- One query per page: it fetches `limit + 1` rows to know whether more exist, with no `COUNT(*)`.
- EF Core queries run asynchronously, and cursor values are sent as SQL parameters. Other `IQueryable` sources (such as in-memory lists) run synchronously.
- Supported key types: `int`, `long`, `short`, `byte`, `uint`, `ulong`, `decimal`, `double`, `float`, `string`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly` and enums. Key values must not be `null`.
- A cursor is opaque base64url text. A cursor that can't be decoded for this query's keys throws `InvalidCursorException`: for example a corrupted cursor, one from a query with a different number of keys, or a non-numeric value for a numeric key. It comes from the client, so report it as a `400`.
- Add a database index on `(key, tieBreaker)`, in the same order.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
