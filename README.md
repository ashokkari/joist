<img src="icon.png" width="64" alt="" align="right">

# Joist

[![CI](https://github.com/ashokkari/joist/actions/workflows/ci.yml/badge.svg)](https://github.com/ashokkari/joist/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore?label=nuget)](https://www.nuget.org/profiles/ashokkari)
![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%20%7C%2011-512BD4)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

**Small packages for the parts of ASP.NET Core and .NET AI apps that every team ends up writing themselves.** Install only the ones you need.

> Formerly published as `Keel.*` (up to 0.2.1). To upgrade, see [the 1.0.0 changelog](CHANGELOG.md#100-2026-12-16).

| Package | What it solves |
|---|---|
| [`Joist.AspNetCore.Idempotency`](src/Joist.AspNetCore.Idempotency) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore.Idempotency)](https://www.nuget.org/packages/Joist.AspNetCore.Idempotency) | A client retries a `POST` after a timeout and you charge the card twice. Runs the request once per `Idempotency-Key` and replays the stored response to retries. |
| [`Joist.AspNetCore.Problems`](src/Joist.AspNetCore.Problems) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore.Problems)](https://www.nuget.org/packages/Joist.AspNetCore.Problems) | Map exception types to RFC 9457 ProblemDetails with one line each, with `traceId` included and nothing leaked from unmapped errors. |
| [`Joist.Pagination`](src/Joist.Pagination) [![NuGet](https://img.shields.io/nuget/v/Joist.Pagination)](https://www.nuget.org/packages/Joist.Pagination) | `Skip/Take` slows down on deep pages and skips or repeats rows when data changes. Keyset (cursor) pagination for any `IQueryable`, including EF Core. No ASP.NET Core dependency. |
| [`Joist.AspNetCore.Pagination`](src/Joist.AspNetCore.Pagination) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore.Pagination)](https://www.nuget.org/packages/Joist.AspNetCore.Pagination) | Binds `?cursor=&limit=` in Minimal APIs, caps page size, and turns bad cursors into 400s. Includes `Joist.Pagination`. |
| [`Joist.AspNetCore`](src/Joist.AspNetCore) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore)](https://www.nuget.org/packages/Joist.AspNetCore) | The four packages above, set up with `AddJoist()` and `UseJoist()`. |
| [`Joist.AI.Budgets`](src/Joist.AI.Budgets) [![NuGet](https://img.shields.io/nuget/v/Joist.AI.Budgets)](https://www.nuget.org/packages/Joist.AI.Budgets) | One tenant or a looping agent runs up your AI bill. Budgets per tenant, user, feature, model or project for any Microsoft.Extensions.AI chat client, from hourly to lifetime, that hold under concurrent calls and survive crashes. Soft limits, prepaid credit, tiered cheaper-model fallback. |
| [`Joist.AspNetCore.Idempotency.Redis`](src/Joist.AspNetCore.Idempotency.Redis) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore.Idempotency.Redis)](https://www.nuget.org/packages/Joist.AspNetCore.Idempotency.Redis) | Idempotency keys shared by every server. Each key is claimed atomically in Redis, so a request retried on several servers at once still runs once. |
| [`Joist.AI.Budgets.Redis`](src/Joist.AI.Budgets.Redis) [![NuGet](https://img.shields.io/nuget/v/Joist.AI.Budgets.Redis)](https://www.nuget.org/packages/Joist.AI.Budgets.Redis) | AI budgets shared by every server. Spending is reserved atomically in Redis, so concurrent calls on several servers can't overspend a budget; reservations of a crashed server expire. |
| [`Joist.AspNetCore.ApiContracts`](src/Joist.AspNetCore.ApiContracts) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore.ApiContracts)](https://www.nuget.org/packages/Joist.AspNetCore.ApiContracts) | A renamed property passes every test and breaks every client. One unit test compares your API with a committed baseline and explains what would break. |
| [`Joist.AspNetCore.Webhooks`](src/Joist.AspNetCore.Webhooks) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore.Webhooks)](https://www.nuget.org/packages/Joist.AspNetCore.Webhooks) | Anyone can post to your webhook URL, and providers deliver the same event more than once. Verifies Stripe, GitHub, Shopify, Slack, Twilio, Standard Webhooks and custom HMAC signatures, rejects replays, processes each event once, and retries slow handlers in the background with a dead-letter store. |
| [`Joist.AspNetCore.Analyzers`](src/Joist.AspNetCore.Analyzers) [![NuGet](https://img.shields.io/nuget/v/Joist.AspNetCore.Analyzers)](https://www.nuget.org/packages/Joist.AspNetCore.Analyzers) | Mistakes that only show up in production: middleware that throws at startup, rate limits and forwarded headers that silently do nothing, unsafe CORS and cookies, middleware in the wrong order. Reported at build time, with few false alarms. |
| [`Joist.EntityFrameworkCore.Migrations`](src/Joist.EntityFrameworkCore.Migrations) [![NuGet](https://img.shields.io/nuget/v/Joist.EntityFrameworkCore.Migrations)](https://www.nuget.org/packages/Joist.EntityFrameworkCore.Migrations) | A scaffolded migration drops a column or locks a big table during a deploy. Flags data loss, renames that break rolling deploys and blocking index builds, in the IDE, in tests, in CI reports and at startup. |

Every package targets .NET 8, 9, 10 and 11, except `Joist.AspNetCore.Analyzers`, which runs in the compiler and adds nothing to your app. They depend only on .NET and ASP.NET Core, except `Joist.AI.Budgets`, which builds on Microsoft.Extensions.AI, the two Redis stores, which use StackExchange.Redis, and `Joist.EntityFrameworkCore.Migrations`, which builds on EF Core. All packages share one version number and are released together; see the [changelog](CHANGELOG.md). They follow semantic versioning: public APIs only change incompatibly in a new major version, and every release is checked against the previous one to make sure.

`Joist.AspNetCore.Idempotency`, `Joist.AspNetCore.Idempotency.Redis`, `Joist.AspNetCore.Problems`, `Joist.AI.Budgets` and `Joist.AI.Budgets.Redis` are trimming and Native AOT compatible: the .NET trimming and AOT analyzers check them on every build.

## Quick start (ASP.NET Core essentials)

```bash
dotnet add package Joist.AspNetCore
```

```csharp
using Joist.AspNetCore.Pagination;
using Joist.Pagination;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddJoist();

var app = builder.Build();
app.UseJoist();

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
  Joist.Pagination/               core keyset pagination (no ASP.NET Core)
  Joist.AspNetCore.Pagination/    Minimal API binding + 400 on bad cursors
  Joist.AspNetCore.Idempotency/   idempotency-key middleware and stores
  Joist.AspNetCore.Problems/      exception → ProblemDetails mapping
  Joist.AspNetCore/               all-in-one package for the four above
  Joist.AI.Budgets/               AI cost budgets for Microsoft.Extensions.AI
  Joist.AspNetCore.ApiContracts/  breaking-change detection for APIs
  Joist.AspNetCore.Idempotency.Redis/  Redis store for idempotency keys
  Joist.AI.Budgets.Redis/         Redis store for AI budgets
  Joist.AspNetCore.Webhooks/      webhook signature verification, deduplication, retries
  Joist.AspNetCore.Analyzers/     Roslyn analyzer for ASP.NET Core production mistakes
  Joist.EntityFrameworkCore.Migrations/            migration safety checks and reports
  Joist.EntityFrameworkCore.Migrations.Analyzers/  its Roslyn analyzer (shipped inside it)
tests/Joist.Tests/                tests for all packages, run on .NET 8, 9, 10 and 11
samples/Joist.Sample/             runnable app + requests.http
benchmarks/Joist.Benchmarks/      BenchmarkDotNet: keyset vs Skip/Take pagination
```

## Building

```bash
dotnet test
dotnet pack -c Release -o artifacts
```

The Redis store tests need a Redis server, and are skipped without one. To run them, point `JOIST_TEST_REDIS` at a Redis you can write test keys to (they expire on their own):

```bash
docker run -d --rm --name joist-redis -p 6379:6379 redis:7-alpine
JOIST_TEST_REDIS=localhost:6379 dotnet test
```

## Releasing

Add the release to [CHANGELOG.md](CHANGELOG.md) and `PackageReleaseNotes` in `src/Directory.Build.props`, then push a tag such as `v1.1.0`. After it is published, set both `Version` and `PackageValidationBaselineVersion` in `src/Directory.Build.props` to that version, so the next release is checked against it (CI builds between releases use `Version` with a `-ci` suffix, and fail if it is below the baseline). GitHub Actions builds, tests on every target framework, packs every package with that version and publishes them to nuget.org using trusted publishing, so no API key is stored in the repository.

## Contributing and security

If Joist saves you time, a ⭐ on GitHub helps other developers find it. Issues and pull requests are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md). Report vulnerabilities privately, as described in [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE)
