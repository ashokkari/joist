# Benchmarks

## Keyset vs Skip/Take pagination

`Joist.Benchmarks/PaginationBenchmarks.cs` fetches one page of 20 orders, newest first, from a 200,000-row SQLite table with an index on `(CreatedAt, Id)`. It compares OFFSET pagination (`OrderByDescending().ThenByDescending().Skip().Take()`) with `Joist.Pagination`'s `ToCursorPageAsync`. Both return the same rows. `PagesIn` is how many pages the client has already read.

```bash
dotnet run -c Release --project benchmarks/Joist.Benchmarks -- --filter '*'
```

Results on 2026-12-17 (BenchmarkDotNet 0.15.8, .NET 10.0.16, EF Core 10.0.16, macOS, Intel Core i5-8259U):

| Method       | PagesIn | Mean       | Ratio | Allocated |
|------------- |-------- |-----------:|------:|----------:|
| Skip/Take    | 0       |   280.2 μs |  1.00 |  61.93 KB |
| Joist keyset | 0       |   296.1 μs |  1.06 |  64.17 KB |
| Skip/Take    | 100     |   319.2 μs |  1.00 |  61.92 KB |
| Joist keyset | 100     |   317.0 μs |  1.00 |  68.83 KB |
| Skip/Take    | 1,000   |   939.2 μs |  1.00 |  61.92 KB |
| Joist keyset | 1,000   |   306.8 μs |  0.33 |  68.83 KB |
| Skip/Take    | 9,000   | 8,354.3 μs |  1.00 |  61.95 KB |
| Joist keyset | 9,000   |   299.6 μs |  0.04 |  68.55 KB |

Keyset pagination takes the same time on every page, because the database seeks straight to the cursor in the index. OFFSET has to walk past every skipped row, so it gets slower the deeper the page: 28 times slower than keyset at page 9,000 here. On the first pages the two are the same.

The numbers are for a local SQLite file. On a database server, network round trips add the same constant to both, and larger tables or rows widen the gap on deep pages.
