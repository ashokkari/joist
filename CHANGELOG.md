# Changelog

All Joist packages share one version number and are released together. This project follows [Semantic Versioning](https://semver.org/): from 1.0, public APIs only change incompatibly in a new major version.

## 1.2.1 (2026-12-17)

- `Joist.AspNetCore.Idempotency`, `Joist.AspNetCore.Idempotency.Redis`, `Joist.AspNetCore.Problems`, `Joist.AI.Budgets` and `Joist.AI.Budgets.Redis` are marked trimming and Native AOT compatible (`IsAotCompatible`), so the .NET trimming and AOT analyzers check them on every build. They already produced no trimming or AOT warnings; no code changed.
- New `benchmarks/Joist.Benchmarks`: BenchmarkDotNet comparison of `Joist.Pagination` keyset pagination with `Skip`/`Take` on EF Core and SQLite.

## 1.2.0 (2026-12-17)

New packages:

- `Joist.AspNetCore.Webhooks`: receive webhooks safely. Verifies signatures for Stripe, GitHub, Shopify, Slack, Twilio, Standard Webhooks (Svix, Clerk, Resend) and any HMAC scheme, with secret rotation and per-tenant secrets. Rejects stale and replayed requests, processes a redelivered event once (using the `Joist.AspNetCore.Idempotency` stores, Redis included), and can run handlers in the background with retries, a dead-letter store and admin endpoints. Works with Minimal APIs (`MapWebhook`, `WithWebhook`), handler classes (`IWebhookHandler`), controllers (`[Webhook]`) and a manual `IWebhookReceiver`.
- `Joist.AspNetCore.Analyzers`: a Roslyn analyzer for ASP.NET Core configuration mistakes (JOIST1001 to JOIST1014): CORS that throws or trusts every origin with credentials, middleware used without its services, endpoint settings without their middleware, forwarded headers that do nothing, middleware in the wrong order, insecure cookies, an unlimited request size, and the developer exception page outside Development. Optional best-practice rules are off by default.
- `Joist.EntityFrameworkCore.Migrations`: migration safety checks (JOIST2001 to JOIST2012) for dropped tables and columns, renames, columns made required, lossy type changes, blocking index builds, uniqueness on existing data, destructive SQL and drop-and-add renames. They run in the IDE (an analyzer inside the package), in tests (`MigrationSafety.AssertSafe`), in CI (Markdown, JSON, SARIF and the GitHub Actions job summary) and at startup (`MigrateSafelyAsync`). Risks are accepted per migration with `[AllowUnsafeMigration]`, and a baseline skips migrations already in production.

`Joist.AI.Budgets`:

- Budgets per feature (`PerFeature`, `ForFeature`), per feature within a tenant (`PerTenantFeature`), per model (`PerModel`, `ForModel`, grouping dated versions under their price entry) and per scope attribute such as project, agent or workflow (`PerAttribute`, `ForAttribute`, with `AIUsageScope.Begin(..., attributes)`).
- Hourly, weekly and lifetime limits next to daily and monthly ones, in any time zone (`TimeZone`), with a configurable first day of the week and monthly billing day, also per tenant.
- Soft limits (`AIBudgetLimits.Soft`) that alert without refusing, and several alert thresholds (`AlertThresholds`), including past 100%.
- Top-ups and prepaid credit with `AIBudgetTopUps.AddAsync`, idempotent with an operation ID.
- Fallback tiers (`AddFallback`, `FallbackTiers`) that switch to a cheaper model only when it can serve the call (tools, images, JSON schema output).
- Reservations have an ID and expire (`ReservationTimeout`): reservations left by a crashed process are released by any instance, a late commit is still charged once, and repeated commits, releases and reservations count once.
- `OnStoreFailure`: fail closed (the default), fail open, or fall back to in-process limits when the store can't be reached. Store failures while reserving now throw `AIUsageLimitException` with the new reason `StoreUnavailable` instead of the store's own exception. A failure while recording a call's cost no longer fails the call: it is retried once, then logged.
- `AIBudgetStatus.EstimateCost`, `CanAffordAsync`, `GetAsync(AIBudgetTarget)` and `RecoverExpiredReservationsAsync`.
- `AIUsageRecord` now has `RequestedModel`, `EstimatedCost`, `IsComplete` (false for an abandoned stream) and `Attributes`. Reasoning text in streams counts toward estimated output tokens.
- New metrics: `joist.ai.fallbacks`, `joist.ai.budget.utilization`, `joist.ai.reservations.active`, `joist.ai.reservations.recovered` and `joist.ai.store.errors`.
- `IAIUsageStore` has new members with default implementations (reservation requests with an ID and expiry, `RecoverExpiredReservationsAsync`, `AddTopUpAsync`), so stores written for 1.1 keep working.

`Joist.AI.Budgets.Redis`:

- Reservation records with expiry, recovery in batches (`MaxRecoveredPerRun`) and a bounded retention (`ReservationRetention`); idempotent reserve, commit and release; top-ups; lifetime counters that never expire; soft limits.
- Refuses a `KeyPrefix` without a hash tag when connected to Redis Cluster.

Other existing packages have no API changes.

Documentation: every package README now opens with a worked example and a screenshot of real output.

## 1.1.0 (2026-12-16)

New packages, for apps that run on more than one server:

- `Joist.AspNetCore.Idempotency.Redis`: a Redis store for idempotency keys. Each key is claimed with one atomic Lua script, so a request retried on several servers at the same instant runs exactly once. Register it with `AddJoistRedisIdempotencyStore("localhost:6379")`.
- `Joist.AI.Budgets.Redis`: a Redis store for AI budgets. Every budget a call falls under is checked and reserved in one atomic Lua script, so concurrent calls on several servers can't overspend. Counters expire when their day or month ends. Register it with `AddJoistRedisAIUsageStore("localhost:6379")`.

Both work with StackExchange.Redis 2.13 and later, including 3.x, and are tested against a real Redis in CI.

The `Joist.AspNetCore.Idempotency` and `Joist.AI.Budgets` READMEs now point to these packages for running more than one instance. Existing packages have no API changes.

## 1.0.0 (2026-12-16)

The first stable release, and the first under the name Joist. Versions up to 0.2.1 were published as `Keel.*`. The name changed because other, unrelated packages already use the `Keel.` prefix on nuget.org, one of them with a very similar icon.

To upgrade from `Keel.*` 0.2.x:

- Replace each package reference: `Keel.Pagination` becomes `Joist.Pagination`, `Keel.AspNetCore.Idempotency` becomes `Joist.AspNetCore.Idempotency`, and so on.
- Replace `Keel` with `Joist` in namespaces and method names: `using Keel.Pagination;` becomes `using Joist.Pagination;`, `AddKeelIdempotency()` becomes `AddJoistIdempotency()`, `UseKeel()` becomes `UseJoist()`.
- `Joist.AI.Budgets`: the meter is now `Joist.AI.Budgets` and its instruments are `joist.ai.tokens`, `joist.ai.cost` and `joist.ai.calls.refused`, so update dashboards and alerts. Budget keys in a custom `IAIUsageStore` now start with `joist-ai:`, so spending recorded under `keel-ai:` keys isn't counted after the upgrade.
- `Joist.AspNetCore.Idempotency`: stored keys now start with `joist:idempotency:`, so requests made before the upgrade aren't replayed after it. Deploy outside busy periods, or let in-flight keys expire first.
- `Joist.AspNetCore.ApiContracts`: the environment variable that accepts changes is now `JOIST_API_CONTRACT_ACCEPT`. Existing `api-contract.json` baselines work unchanged.

Other changes:

- New package icon.
- Public APIs are now stable: minor and patch releases won't remove or change them. From 1.1 on, each release is checked automatically against the previous one on nuget.org, and the build fails on an incompatible change.

## 0.2.1 (2026-12-16)

No code changes.

- The source repository is public: https://github.com/ashokkari/keel.
- Packages link to it and support Source Link, so debuggers can step into Keel's source.
- Every package now has an icon and release notes on nuget.org.

## 0.2.0 (2026-12-16)

New packages:

- **Keel.AI.Budgets**: cost control for Microsoft.Extensions.AI chat clients.
  - Budgets per tenant, per user and in total, per UTC day and month. The estimated cost of a call is reserved before it is sent, so concurrent calls can't overspend.
  - Cost and tokens per request, tenant, user and feature, from your own price table, including cached input tokens.
  - Cheaper-model fallback near a limit, one-time budget alerts, and limits on calls per request and repeated identical calls.
  - On .NET 8 and 9 it requires System.Text.Json 10.0.16, because Microsoft.Extensions.AI 10.x depends on versions affected by CVE-2026-128145 and CVE-2026-136570.
- **Keel.AspNetCore.ApiContracts**: breaking-change detection in a unit test.
  - Reads endpoints, parameters, request bodies and responses of Minimal APIs and controllers.
  - Compares them with a committed baseline and reports breaking, potentially breaking and safe changes.

The other five packages are unchanged.

## 0.1.2 (2026-12-15)

No code changes.

- Corrected every package README to match what the package does, and fixed code samples that didn't compile.

## 0.1.1 (2026-12-15)

No code changes.

- Removed links to the source repository, which was private.
- 0.1.0 is unlisted on nuget.org.

## 0.1.0 (2026-12-15)

First release:

- **Keel.AspNetCore.Idempotency**: idempotency keys; retried requests get the stored response.
- **Keel.AspNetCore.Problems**: map exceptions to RFC 9457 ProblemDetails, one line per type.
- **Keel.Pagination**: keyset (cursor) pagination for any `IQueryable`, including EF Core.
- **Keel.AspNetCore.Pagination**: cursor pagination for Minimal APIs.
- **Keel.AspNetCore**: all of the above in one package.
