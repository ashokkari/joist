# Joist.AI.Budgets.Redis

A Redis store for [Joist.AI.Budgets](https://www.nuget.org/packages/Joist.AI.Budgets), for apps that run on more than one server. Every instance shares the same budget counters, and spending is reserved atomically on the Redis server, so concurrent AI calls on any number of servers can't together go over a tenant's or user's budget.

Targets .NET 8, 9, 10 and 11. Works with StackExchange.Redis 2.13 and later, including 3.x, and with Redis-compatible servers such as Valkey.

```bash
dotnet add package Joist.AI.Budgets.Redis
```

## Usage

```csharp
using Joist.AI.Budgets;

builder.Services.AddJoistAIBudgets(o =>
{
    o.Prices.Add("gpt-4.1", input: 2.00m, output: 8.00m);
    o.PerTenant.PerDay = 20m;
});
builder.Services.AddJoistRedisAIUsageStore("localhost:6379");
```

If the app already has a Redis connection, register it and call the overload without a connection string:

```csharp
using StackExchange.Redis;

builder.Services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddJoistRedisAIUsageStore(o => o.Database = 3);
```

Budgets, prices, fallback and loop limits are configured as described in the [Joist.AI.Budgets README](https://github.com/ashokkari/joist/tree/main/src/Joist.AI.Budgets).

## How it works

- Before a call, one Lua script checks every budget the call falls under (total, tenant and user, per day and per month) and reserves the estimated cost on all of them, or on none if any would go over. It runs atomically on the Redis server, so two instances can't both take the last of a budget.
- After the call, the estimate is released and the actual cost is added. A failed call releases its reservation and spends nothing.
- Each budget is one Redis hash that expires when its day or month ends (UTC). Nothing needs cleaning up.
- Amounts are stored as whole billionths of your currency, so small per-call costs add up exactly.

## Things to know

- **Redis Cluster:** a call's budgets are reserved in one script, and Redis Cluster only runs a script on keys in one slot. The default `KeyPrefix`, `{joist-ai}:`, contains a hash tag that puts every budget counter in the same slot. If you change the prefix on a cluster, keep a hash tag in it, such as `{billing-ai}:`. All counters then live on one shard, which is fine for budget counters: there is one small hash per budget per period.
- If Redis can't be reached when a call starts, the call fails with the Redis client's exception instead of running unchecked.
- Changing `KeyPrefix` or `Database` starts every budget again from zero.

The store is tested against a real Redis, including 300 concurrent reservations from two connections and 60 concurrent chat calls through two clients that share one tenant budget.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
