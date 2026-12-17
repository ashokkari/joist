# Joist.AspNetCore.Idempotency

Idempotency keys for ASP.NET Core. A client that retries a `POST` after a timeout gets the stored response, instead of creating a second order or charge.

Targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.AspNetCore.Idempotency
```

## Example

A phone app sends `POST /payments`. The card is charged, but the connection drops before the response arrives, so the app retries. Without idempotency the customer pays twice. With it, the retry gets the first response back and the handler doesn't run again:

![Terminal: the first POST returns 201 Created, the retry returns the same 201 with Idempotent-Replayed: true, the same key with a different amount returns 422, and the server log shows one charge](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/idempotency.png)

Real output from a sample app. The retry replays the stored `201`, a different body with the same key is rejected with `422`, and the server log shows one charge. The same protection fits order placement, sign-ups, transfers, sending emails or SMS, and any `POST` a client may repeat after a timeout.

## Usage

```csharp
builder.Services.AddJoistIdempotency(o =>
{
    o.Expiration = TimeSpan.FromHours(24);   // how long responses are replayed (default 24 h)
    o.LockTimeout = TimeSpan.FromMinutes(1); // how long a running request holds its key (default 1 min)
});

var app = builder.Build();
app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.UseJoistIdempotency();   // after auth, so keys are scoped per user

app.MapPost("/payments", Pay).WithIdempotency(required: true);
app.MapPost("/carts", CreateCart).WithIdempotency(expiration: TimeSpan.FromMinutes(10));

// Controllers: [Idempotent(Required = true, ExpirationSeconds = 600)]
```

Clients send a unique key per operation, and the same key when they retry it:

```http
POST /payments
Idempotency-Key: 3f2c9a7e-5b1d-4c8e-9f60-2a7d1e4b8c05
Content-Type: application/json

{ "amount": 42.50 }
```

## What happens

| Situation | Response |
|---|---|
| First request with a key | Runs normally; the response is stored |
| Retry with the same key and body | Stored response replayed, with header `Idempotent-Replayed: true` |
| Same key, different body | `422` ProblemDetails |
| Same key while the first is still running | `409` ProblemDetails with `Retry-After: 1` |
| No key on a `required: true` endpoint | `400` ProblemDetails |
| Key longer than 255 characters, or sent twice | `400` ProblemDetails |
| Handler returns 5xx or throws | Not stored; the key is freed so the client can retry |
| Endpoint without `.WithIdempotency()` | Header ignored |

- Only endpoints marked with `.WithIdempotency()` or `[Idempotent]` are affected. Without `required: true`, requests with no key run normally.
- The fingerprint that detects a reused key covers the method, path, query string and body.
- A key belongs to one user and one endpoint. The same key on another endpoint, or from another user, is a separate request. Users are identified by their `NameIdentifier` claim (change this with `ScopeResolver`).
- Responses below 500 are stored, including 4xx. Change this with `ShouldStoreStatusCode`.
- A replay restores the status code, body, `Content-Type`, and the `Location`, `ETag`, `Content-Location` and `Last-Modified` headers. Add more with `ReplayedHeaders`.
- Responses larger than `MaxResponseBodySize` (1 MiB) are returned normally but not stored.
- Rename the header with `HeaderName` and change the key limit with `MaxKeyLength`.

## Running more than one instance

The default store is in memory, so each server has its own keys. To share keys between servers, use Redis with [`Joist.AspNetCore.Idempotency.Redis`](https://www.nuget.org/packages/Joist.AspNetCore.Idempotency.Redis). It claims each key atomically, so a request retried on several servers at the same instant still runs once:

```csharp
builder.Services.AddJoistIdempotency();
builder.Services.AddJoistRedisIdempotencyStore("localhost:6379");
```

Without Redis, you can register any `IDistributedCache` (SQL Server, for example) and switch the store:

```csharp
builder.Services.AddDistributedSqlServerCache(o => { /* ... */ });
builder.Services.AddJoistIdempotency().AddJoistDistributedIdempotencyStore();
```

`IDistributedCache` has no atomic "set if absent", so this store doesn't strictly guarantee that two requests arriving at the same instant on different servers run only once. For another database, implement `IIdempotencyStore` (3 methods) with an atomic insert and register it with `services.AddSingleton<IIdempotencyStore, MyStore>()`.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
