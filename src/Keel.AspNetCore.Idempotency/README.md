# Keel.AspNetCore.Idempotency

Idempotency keys for ASP.NET Core. A client that retries a `POST` after a timeout gets the stored response instead of creating a second order or charge.

```bash
dotnet add package Keel.AspNetCore.Idempotency
```

```csharp
builder.Services.AddKeelIdempotency(o =>
{
    o.Expiration = TimeSpan.FromHours(24);   // how long responses are replayed
    o.LockTimeout = TimeSpan.FromMinutes(1); // how long a running request holds its key
});

app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.UseKeelIdempotency();                    // after auth, so keys are scoped per user

app.MapPost("/payments", Pay).WithIdempotency(required: true);
// Controllers: [Idempotent(Required = true)]
```

| Situation | Response |
|---|---|
| First request with a key | Runs normally; the response is stored |
| Retry with the same key and body | Stored response replayed, with header `Idempotent-Replayed: true` |
| Same key, different body | `422` ProblemDetails |
| Same key while the first is still running | `409` with `Retry-After` |
| No key on a `required: true` endpoint | `400` ProblemDetails |
| Handler fails with 5xx or throws | Not stored; the key is freed so the client can retry |

The request fingerprint covers method, path, query string and body. Keys are scoped per authenticated user (configure with `ScopeResolver`).

## Running more than one instance

The default store is in-memory. Register any `IDistributedCache` (Redis, SQL Server) and call:

```csharp
builder.Services.AddStackExchangeRedisCache(o => o.Configuration = "...");
builder.Services.AddKeelIdempotency().AddKeelDistributedIdempotencyStore();
```

`IDistributedCache` has no atomic "set if absent", so this store doesn't strictly guarantee that two requests arriving at the same instant on different servers run only once. For that, implement `IIdempotencyStore` (3 methods) with Redis `SET NX`.

Part of [Keel](https://github.com/ashokkari/keel). MIT license.
