# Joist.AI.Budgets.Redis

A Redis store for [Joist.AI.Budgets](https://www.nuget.org/packages/Joist.AI.Budgets), for apps that run on more than one server. Every instance shares the same budget counters, and spending is reserved atomically on the Redis server, so concurrent AI calls on any number of servers can't together go over a budget. Reservations left by a crashed instance expire and are released, and retries never count twice.

Targets .NET 8, 9, 10 and 11. Works with StackExchange.Redis 2.13 and later, including 3.x, and with Redis-compatible servers such as Valkey.

```bash
dotnet add package Joist.AI.Budgets.Redis
```

## Example

A tenant buys prepaid AI credit, and the app runs on several servers. Every server must see the same balance, a payment that is reported twice must be credited once, and a server that crashes in the middle of a call must not hold the credit forever:

![Terminal: a $0.05 top-up applied twice is credited once; two servers spending at once stop after four calls with $0.0084 left; a server killed mid-call leaves $0.0104 reserved, which another server releases once it expires](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/ai-budgets-redis.png)

Real output from a console app run as separate processes against one Redis. The two servers together make only the four calls the credit covers. The crashed call's reservation is released after `ReservationTimeout`, set to 5 seconds here so the example is short (the default is 10 minutes).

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

- Before a call, one Lua script checks every budget the call falls under (total, tenant, user, feature, model, attributes, for each period) and reserves the estimated cost on all of them, or on none if any would go over. It runs atomically on the Redis server, so two instances can't both take the last of a budget.
- The script also records the reservation under its ID, with its expiry. Reserving again with the same ID, as a retry after a timeout would, reserves nothing more.
- After the call, the estimate is released and the actual cost is added. A failed call releases its reservation and spends nothing. Committing or releasing twice has no further effect.
- If an instance crashes mid-call, its reservations expire (`ReservationTimeout` in the budget options, 10 minutes). Every instance releases expired reservations regularly, in batches of `MaxRecoveredPerRun`, so a crash doesn't block a budget until the period ends. A call that finishes after its reservation expired is still charged, once.
- Each budget is one Redis hash (spent, reserved, top-ups) that expires when its period ends. Lifetime budgets don't expire. Reservation records are kept for `ReservationRetention` (1 hour) after they are settled or expire, which bounds memory to a few hundred bytes per call in that window. Nothing needs cleaning up.
- Amounts are stored as whole billionths of your currency, so small per-call costs add up exactly.

## Things to know

- **Redis Cluster:** a call's budgets are reserved in one script, and Redis Cluster only runs a script on keys in one slot. The default `KeyPrefix`, `{joist-ai}:`, contains a hash tag that puts every budget counter and reservation record in the same slot. If you change the prefix on a cluster, keep a hash tag in it, such as `{billing-ai}:`; the store refuses a prefix without one when it is connected to a cluster. All budget traffic then goes to one shard. That is what keeps every limit exact: a call's tenant and total budgets are checked together, and they can't be split across shards without losing that.
- **When Redis can't be reached**, calls are refused by default (`AIUsageLimitException` with `StoreUnavailable`), so nothing runs unchecked. Set `OnStoreFailure` in the budget options to `FailOpen` or `LocalFallback` to keep calls going during an outage; see the [Joist.AI.Budgets README](https://github.com/ashokkari/joist/tree/main/src/Joist.AI.Budgets#when-the-store-is-down).
- Redis is the enforcement mechanism, not an audit trail: counters expire with their period. To keep a history of every call, store the `AIUsageRecord` that `OnUsage` receives in your own database.
- Changing `KeyPrefix` or `Database` starts every budget again from zero. So does changing a budget's time zone or billing day, since its periods change.
- During a rolling upgrade from 1.1, counts stay right, since each instance settles the reservations it made. Instances still on 1.1 ignore top-ups until they are upgraded.

The store is tested against a real Redis, including 300 concurrent reservations from two connections, 800 concurrent calls on shared and separate budgets with retried reservations and duplicate commits, recovery of an instance's expired reservations by another, prepaid credit shared by two clients, and a Redis that can't be reached.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
