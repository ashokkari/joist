# Joist.AspNetCore.Idempotency.Redis

A Redis store for [Joist.AspNetCore.Idempotency](https://www.nuget.org/packages/Joist.AspNetCore.Idempotency), for apps that run on more than one server. A request retried against several instances at the same moment runs exactly once: the others get `409` while it runs, and the stored response afterwards, from any instance.

Targets .NET 8, 9, 10 and 11. Works with StackExchange.Redis 2.13 and later, including 3.x, and with Redis-compatible servers such as Valkey.

```bash
dotnet add package Joist.AspNetCore.Idempotency.Redis
```

## Example

Behind a load balancer, a client's retries can land on different servers. With the in-memory store each server keeps its own keys, so two servers can both run the request. With Redis they share them:

![Terminal: four simultaneous retries across two servers give one 201 and three 409s, later retries on both servers replay the stored 201, and the logs show one charge](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/idempotency-redis.png)

Real output from two instances of a sample app sharing one Redis. Four retries arrive at the same moment: one runs, the others get `409` with `Retry-After`. Later retries on either server get the stored response, and there is one charge in total.

## Usage

```csharp
builder.Services.AddJoistIdempotency();
builder.Services.AddJoistRedisIdempotencyStore("localhost:6379");
```

If the app already has a Redis connection, register it and call the overload without a connection string:

```csharp
using StackExchange.Redis;

builder.Services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddJoistRedisIdempotencyStore(o =>
{
    o.KeyPrefix = "orders-api:idempotency:"; // default "joist:idempotency:"
    o.Database = 2;                           // default: the connection's default database
});
```

Everything else, such as `UseJoistIdempotency()`, `.WithIdempotency()` and the options, works as described in the [Joist.AspNetCore.Idempotency README](https://github.com/ashokkari/joist/tree/main/src/Joist.AspNetCore.Idempotency).

## How it works

- A request claims its key with a Lua script that runs atomically on the Redis server. It reads the key and, only if it is absent, stores a marker that expires after `LockTimeout`. Of any number of concurrent requests with the same key, exactly one gets the claim.
- When the handler finishes, the response is stored under the key for `Expiration`, and replayed to every retry.
- If the handler fails (5xx or an exception), the claim is deleted so the client can retry. A stored response is never deleted this way.
- Each key is one Redis string, which expires on its own. Nothing needs cleaning up.

## Things to know

- Set `LockTimeout` longer than your slowest idempotent request. If a request runs past it, its claim expires and a retry can run the handler a second time.
- Responses are stored in Redis, up to `MaxResponseBodySize` (1 MiB by default) each. Size Redis for your write volume times `Expiration`, or lower either one.
- Keys work with Redis Cluster: each request uses one key.
- Changing `KeyPrefix` or `Database` on a running system means earlier keys aren't found, so their requests could run again.

The store is tested against a real Redis, including 100 concurrent claims from two connections and 20 concurrent HTTP requests spread over two app instances.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
