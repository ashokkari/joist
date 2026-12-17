# Joist.AI.Budgets

Cost control for AI calls in .NET. It works with any `IChatClient` from Microsoft.Extensions.AI, such as OpenAI, Azure OpenAI, Ollama, or any provider with an `IChatClient` adapter.

- **Budgets for anything you bill or watch:** in total, per tenant, user, feature, model, or any attribute such as project, agent or workflow. Per hour, day, week, month (from any billing day) or lifetime, in any time zone. Calls that would exceed a budget are refused before they are sent, even when many run at once.
- **Hard and soft limits, top-ups and prepaid credit.** Soft limits only alert; top-ups raise a budget for the current period.
- **Cost per request, tenant and feature**, from your own price table, with estimates before a call.
- **Cheaper-model fallback in tiers**, such as a balanced model at 80% and an economy model at 95%, that only switches to a model able to serve the call.
- **Reliable accounting:** reservations expire if a process crashes, commits are idempotent, and you choose what happens when the store is down.
- **Loop limits**, which stop an agent that makes too many calls, or the same call again and again, in one request.

Targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.AI.Budgets
```

## Example

A SaaS product has an AI support chat. One customer's script calls it in a loop, or an agent keeps repeating the same tool call, and the month's model bill arrives with a surprise. With a daily budget per tenant, calls get cheaper as the budget runs low, an alert fires, and the call that would overspend is refused before it is sent to the provider:

![Terminal: calls cost $0.0104 on gpt-4.1 until 80% of the $0.05 daily budget, then switch to gpt-4.1-mini at $0.0021, an alert fires at 90%, call 9 is refused before sending; an agent repeating the same messages is stopped on the fourth attempt](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/ai-budgets.png)

Real output from a console app using this package. The model is a stand-in that reports about 2,000 input and 800 output tokens per call, priced at gpt-4.1 and gpt-4.1-mini rates; the budget is $0.05 so the example is short. The same setup caps spend per user, per feature or per model, and enforces prepaid credit or free-tier limits.

## Usage

```csharp
using Joist.AI.Budgets;
using Microsoft.Extensions.AI;
using OpenAI;

builder.Services.AddJoistAIBudgets(o =>
{
    // Price per million tokens, in your budget's currency. These are example figures:
    // use your provider's current price list.
    o.Prices.Add("gpt-4.1", input: 2.00m, output: 8.00m, cachedInput: 0.50m);
    o.Prices.Add("gpt-4.1-mini", input: 0.40m, output: 1.60m, cachedInput: 0.10m);

    o.PerTenant.PerDay = 20m;
    o.PerTenant.PerMonth = 300m;
    o.ForTenant("big-customer", perMonth: 5_000m);   // a larger plan
    o.PerUser.PerDay = 2m;

    o.FallbackModel = "gpt-4.1-mini";   // used once 90% of a budget is spent (FallbackAt)
    o.MaxCallsPerScope = 15;            // most model calls in one request

    o.OnBudgetAlert = (alert, ct) =>
    {
        Console.WriteLine($"{alert.Budget.Name}: {alert.Budget.Spent} of {alert.Budget.Limit} spent");
        return ValueTask.CompletedTask;
    };
});

builder.Services.AddChatClient(new OpenAIClient(apiKey).GetChatClient("gpt-4.1").AsIChatClient())
    .UseFunctionInvocation()
    .UseJoistBudgets();   // after UseFunctionInvocation, so every round trip to the model counts
```

Say who each request's calls are for, by starting a scope. In ASP.NET Core, a middleware does it once for every request:

```csharp
using System.Security.Claims;

app.Use(async (context, next) =>
{
    using var scope = AIUsageScope.Begin(
        tenant: context.User.FindFirst("tenant_id")?.Value,
        user: context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
        feature: context.GetEndpoint()?.DisplayName);
    await next(context);
});

app.MapPost("/support/answer", async (Question question, IChatClient chat) =>
{
    var answer = await chat.GetResponseAsync(question.Text);
    var usage = AIUsageScope.Current!;
    return new { answer.Text, usage.Cost, usage.InputTokens, usage.OutputTokens };
});
```

In a background job, wrap each unit of work in `AIUsageScope.Begin(...)` the same way.

## What happens

| Situation | Result |
|---|---|
| The call's estimated cost fits in every budget that applies | Sent; its actual cost is recorded afterwards |
| It doesn't fit in one of them | `AIUsageLimitException` (`BudgetExceeded`), nothing sent |
| A budget reaches a fallback tier and the tier's model can serve the call | Sent to that cheaper model instead |
| The scope already made `MaxCallsPerScope` calls | `AIUsageLimitException` (`TooManyCalls`) |
| The same messages already went to the same model `MaxIdenticalCallsPerScope` times (default 3) | `AIUsageLimitException` (`RepeatedCall`) |
| A budget reaches an alert threshold (default 90%) | `OnBudgetAlert` runs and a warning is logged, once per threshold, budget and period |
| A soft limit is reached or passed | Alerts only; the call is sent |
| The model has no price | Refused before sending (set `RequirePrices = false` to allow it at cost 0) |
| The provider fails before answering | Nothing is charged |
| A stream fails or is abandoned after some output | Charged for what was received; the record says `IsComplete = false` |
| The budget store can't be reached | `AIUsageLimitException` (`StoreUnavailable`), nothing sent, unless `OnStoreFailure` says otherwise |

Return `BudgetExceeded`, `TooManyCalls` and `RepeatedCall` as `429 Too Many Requests` and `StoreUnavailable` as `503 Service Unavailable`. With [Joist.AspNetCore.Problems](https://www.nuget.org/packages/Joist.AspNetCore.Problems):

```csharp
using Microsoft.AspNetCore.Mvc;

builder.Services.AddJoistProblemDetails(o => o.Map<AIUsageLimitException>((ex, http) =>
    ex.Reason == AIUsageLimitReason.StoreUnavailable
        ? new ProblemDetails { Status = 503, Title = "AI usage can't be checked right now" }
        : new ProblemDetails { Status = 429, Title = "AI usage limit reached", Detail = ex.Message }));
```

## Budgets

Every budget has a limit per hour, day, week, month or lifetime; set any of them. A call is checked against every budget that applies to it, in one atomic step.

```csharp
builder.Services.AddJoistAIBudgets(o =>
{
    o.Prices.Add("gpt-4.1", input: 2.00m, output: 8.00m);
    o.Prices.Add("gpt-4.1-mini", input: 0.40m, output: 1.60m);

    o.Total.PerMonth = 10_000m;                                // the whole app
    o.PerTenant.PerHour = 5m;                                  // each tenant
    o.PerTenant.PerMonth = 300m;
    o.ForTenant("big-customer", l => { l.PerMonth = 5_000m; l.MonthStartsOnDay = 12; });
    o.PerUser.PerWeek = 10m;                                   // each user, within their tenant
    o.PerFeature.PerDay = 200m;                                // each feature, across tenants
    o.ForFeature("deep-research", l => l.PerDay = 50m);
    o.PerTenantFeature.PerDay = 10m;                           // each feature within each tenant
    o.ForModel("gpt-4.1", l => l.PerDay = 500m);               // one model, all its dated versions
    o.PerAttribute("project").PerMonth = 1_000m;               // each project
    o.PerAttribute("agent").PerDay = 25m;                      // each agent

    o.TimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");   // when days start
    o.FirstDayOfWeek = DayOfWeek.Monday;
});
```

Attributes come from the scope, and inner scopes inherit them:

```csharp
var attributes = new Dictionary<string, string> { ["project"] = "alpha", ["agent"] = "researcher" };
using var scope = AIUsageScope.Begin(tenant: "acme", user: "ann", feature: "research", attributes);
```

**Soft limits** never refuse a call. They raise alerts, also past 100%, and count toward fallback tiers:

```csharp
builder.Services.AddJoistAIBudgets(o =>
{
    o.Prices.Add("gpt-4.1", input: 2.00m, output: 8.00m);
    o.PerTenant.PerMonth = 300m;
    o.PerTenant.Soft = true;
    o.AlertThresholds.Add(0.5);
    o.AlertThresholds.Add(0.8);
    o.AlertThresholds.Add(1.0);   // alert.Exceeded is true past the limit
    o.AlertThresholds.Add(1.5);
});
```

**Top-ups and prepaid credit.** `AIBudgetTopUps` adds to a budget's limit for its current period. Give an operation ID, such as a payment ID, so a retried request can't add credit twice. For prepaid credit, set a lifetime limit of 0 and top it up:

```csharp
builder.Services.AddJoistAIBudgets(o =>
{
    o.Prices.Add("gpt-4.1", input: 2.00m, output: 8.00m);
    o.PerTenant.Lifetime = 0m;
});

app.MapPost("/billing/credit", async (Purchase purchase, AIBudgetTopUps topUps) =>
{
    var added = await topUps.AddAsync(AIBudgetTarget.ForTenant(purchase.TenantId), AIBudgetPeriod.Lifetime,
        purchase.Amount, operationId: purchase.PaymentId);
    return added ? Results.Ok() : Results.Conflict("This payment was already applied.");
});
```

## Fallback models

Add tiers of cheaper models. Once a budget that applies to a call reaches a tier's threshold, the call goes to that tier's model, if it can do what the call needs: tool calling, image input, or JSON output that follows a schema. Otherwise a lower tier that can is used, or the requested model.

```csharp
builder.Services.AddJoistAIBudgets(o =>
{
    o.Prices.Add("gpt-4.1", input: 2.00m, output: 8.00m);
    o.Prices.Add("gpt-4.1-mini", input: 0.40m, output: 1.60m);
    o.Prices.Add("gpt-4.1-nano", input: 0.10m, output: 0.40m);
    o.PerTenant.PerMonth = 300m;

    o.AddFallback(0.80, "gpt-4.1-mini");
    o.AddFallback(0.95, "gpt-4.1-nano", AIModelCapabilities.Tools);   // no images or JSON schemas
});
```

`AIUsageRecord.RequestedModel` and `UsedFallbackModel` show what happened, and the `joist.ai.fallbacks` metric counts it.

## How budgets stay correct under load

Before a call is sent, its cost is estimated: the input text at about 4 characters per token, plus `ChatOptions.MaxOutputTokens` (or `DefaultReservedOutputTokens`, 1,024). That amount is reserved on every budget that applies, in one atomic step. When the call returns, the reservation is replaced by the actual cost from the provider's token counts.

So 100 simultaneous requests can't all spend the same remaining $5. A call whose output is longer than its reservation can take a budget slightly over its limit, by at most that difference. To prevent that, set `MaxOutputTokens`.

Each reservation has an ID and an expiry (`ReservationTimeout`, 10 minutes):

- If a process crashes mid-call, its reservations expire and any instance releases them on its next call (every `ReservationRecoveryInterval`, 30 seconds), so a crash doesn't block a budget until the period ends.
- A call that finishes after its reservation expired is still charged, once.
- Committing or releasing a reservation twice, or retrying a reservation, has no further effect.
- If recording a call's cost fails, the call still returns its answer; the failure is logged and counted in `joist.ai.store.errors`.

Costs come from your price table and the provider's token counts, including cached input tokens. They are estimates, not your invoice. When a provider reports no token counts, Joist estimates them from the text and marks the record `IsEstimated`.

## When the store is down

`OnStoreFailure` decides what happens to calls when the budget store (such as Redis) can't be reached:

| Mode | Calls | Risk |
|---|---|---|
| `FailClosed` (default) | Refused with `StoreUnavailable` | None: nothing can overspend |
| `FailOpen` | Sent without a check; their cost is added if the store is back when they end | Unlimited spending during the outage |
| `LocalFallback` | Checked against an in-memory store in each process, with the same limits | Each instance can spend up to each limit on its own |

## Reading usage and estimating

- `AIUsageScope.Current` gives the cost and tokens of the current request.
- `AIBudgetStatus.GetAsync(tenant, user)` gives spent, reserved, top-ups and remaining for each budget, such as for a "you have $5 left this month" message. `GetAsync(AIBudgetTarget.ForFeature("search"))` reads one budget.
- `AIBudgetStatus.EstimateCost(messages, options)` gives the most a call could cost, which is what it would reserve. `CanAffordAsync(messages, options)` says whether it would fit now, for the current scope. It is advisory: the call is checked again when made.
- `OnUsage` receives an `AIUsageRecord` for every call (model, requested model, tenant, user, feature, attributes, tokens, estimated and actual cost, duration, whether it was complete), for storing in your own database.
- Metrics, on the meter `Joist.AI.Budgets`. Add it to OpenTelemetry with `.AddMeter("Joist.AI.Budgets")`.

| Instrument | Type | Tags |
|---|---|---|
| `joist.ai.tokens` | Counter | `model`, `feature`, `token.type` |
| `joist.ai.cost` | Counter | `model`, `feature` |
| `joist.ai.calls.refused` | Counter | `reason` |
| `joist.ai.fallbacks` | Counter | `model.requested`, `model` |
| `joist.ai.budget.utilization` | Histogram, share of a budget spent after each call | `budget.level`, `budget.period` |
| `joist.ai.reservations.active` | UpDownCounter, calls running in this process | |
| `joist.ai.reservations.recovered` | Counter, expired reservations released | |
| `joist.ai.store.errors` | Counter | `operation`, `handling` |

## Running more than one instance

Budget counters are kept in memory, per process, and reset when the app restarts. To share budgets between instances, keep them in Redis with [`Joist.AI.Budgets.Redis`](https://www.nuget.org/packages/Joist.AI.Budgets.Redis), which reserves spending atomically on the Redis server:

```csharp
builder.Services.AddJoistAIBudgets(o => { /* ... */ });
builder.Services.AddJoistRedisAIUsageStore("localhost:6379");
```

For another database, implement `IAIUsageStore` with an atomic reserve step, and register it with `services.AddSingleton<IAIUsageStore, MyStore>()` before `AddJoistAIBudgets`. Five methods are required; reservation IDs and expiry, recovery and top-ups are optional members with default implementations.

Joist doesn't fetch provider prices: providers don't publish them in a form that can be read reliably, so prices stay in your configuration. Budgets use one currency, the one your prices are in.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
