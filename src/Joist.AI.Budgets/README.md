# Joist.AI.Budgets

Cost control for AI calls in .NET. It works with any `IChatClient` from Microsoft.Extensions.AI, such as OpenAI, Azure OpenAI, Ollama, or any provider with an `IChatClient` adapter.

- **Budgets per tenant, user and in total**, per day and per month. Calls that would exceed a budget are refused before they are sent, even when many run at once.
- **Cost per request, tenant and feature**, from your own price table.
- **Cheaper-model fallback** when a budget is nearly used up.
- **Loop limits**, which stop an agent that makes too many calls, or the same call again and again, in one request.

Targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.AI.Budgets
```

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
| A budget is at `FallbackAt` (default 90%) and `FallbackModel` is set | Sent to the fallback model instead |
| The scope already made `MaxCallsPerScope` calls | `AIUsageLimitException` (`TooManyCalls`) |
| The same messages already went to the same model `MaxIdenticalCallsPerScope` times (default 3) | `AIUsageLimitException` (`RepeatedCall`) |
| A budget reaches `AlertAt` (default 90%) | `OnBudgetAlert` runs and a warning is logged, once per budget and period |
| The model has no price | Refused before sending (set `RequirePrices = false` to allow it at cost 0) |
| The provider fails before answering | Nothing is charged |

Return refusals as `429 Too Many Requests`. With [Joist.AspNetCore.Problems](https://www.nuget.org/packages/Joist.AspNetCore.Problems):

```csharp
builder.Services.AddJoistProblemDetails(o => o.Map<AIUsageLimitException>(429, "AI usage limit reached"));
```

## How budgets stay correct under load

Before a call is sent, its cost is estimated: the input text at about 4 characters per token, plus `ChatOptions.MaxOutputTokens` (or `DefaultReservedOutputTokens`, 1,024). That amount is reserved on every budget that applies, in one atomic step. When the call returns, the reservation is replaced by the actual cost from the provider's token counts.

So 100 simultaneous requests can't all spend the same remaining $5. A call whose output is longer than its reservation can take a budget slightly over its limit, by at most that difference. To prevent that, set `MaxOutputTokens`.

Costs come from your price table and the provider's token counts, including cached input tokens. They are estimates, not your invoice. When a provider reports no token counts, Joist estimates them from the text and marks the record `IsEstimated`.

## Reading usage

- `AIUsageScope.Current` gives the cost and tokens of the current request.
- `AIBudgetStatus.GetAsync(tenant, user)` gives spent, reserved and remaining for each budget, such as for a "you have $5 left this month" message.
- `OnUsage` receives an `AIUsageRecord` for every call (model, tenant, user, feature, tokens, cost, duration), for storing in your own database.
- Metrics, on the meter `Joist.AI.Budgets`: `joist.ai.tokens`, `joist.ai.cost` (tagged with model and feature) and `joist.ai.calls.refused` (tagged with reason). Add the meter to OpenTelemetry with `.AddMeter("Joist.AI.Budgets")`.

## Running more than one instance

Budget counters are kept in memory, per process, and reset when the app restarts. Periods are UTC days and calendar months. To share budgets between instances, keep them in Redis with [`Joist.AI.Budgets.Redis`](https://www.nuget.org/packages/Joist.AI.Budgets.Redis), which reserves spending atomically on the Redis server:

```csharp
builder.Services.AddJoistAIBudgets(o => { /* ... */ });
builder.Services.AddJoistRedisAIUsageStore("localhost:6379");
```

For another database, implement `IAIUsageStore` (5 methods) with an atomic reserve step, and register it with `services.AddSingleton<IAIUsageStore, MyStore>()` before `AddJoistAIBudgets`.

Part of [Joist](https://github.com/ashokkari/joist). MIT license. Questions and bug reports: [GitHub issues](https://github.com/ashokkari/joist/issues).
