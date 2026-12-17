# Joist.AspNetCore.Webhooks

Receive webhooks safely in ASP.NET Core. Each request is verified against its provider's signature before your code runs. Stale and replayed requests are rejected, and a redelivered event is processed once. Handlers can run inline or in the background, with retries and a dead-letter store.

Targets .NET 8, 9, 10 and 11.

```bash
dotnet add package Joist.AspNetCore.Webhooks
```

## Example

A shop fulfils orders when Stripe sends `checkout.session.completed`. Anyone who finds the URL can post a fake event, and Stripe itself redelivers events when it doesn't get a timely answer. Without checks, the first ships free goods and the second ships an order twice:

![Terminal: a forged Stripe event is rejected with 401, the real signed event returns 200, its redelivery returns 200 with Webhook-Duplicate: true, and the server log shows the order fulfilled once](https://raw.githubusercontent.com/ashokkari/joist/main/docs/images/webhooks.png)

Real output from a sample app. The forged event never reaches your code, the real one does, and the redelivery is acknowledged so Stripe stops retrying, but the handler doesn't run again. The same applies to GitHub pushes, Shopify orders, Slack commands, Twilio messages and any Standard Webhooks sender such as Clerk or Resend.

## Usage

```csharp
using Joist.AspNetCore.Webhooks;

builder.Services.AddJoistWebhooks(webhooks => webhooks
    .AddStripe("stripe", builder.Configuration["Stripe:WebhookSecret"])
    .AddGitHub("github", builder.Configuration["GitHub:WebhookSecret"]));

var app = builder.Build();
app.UseJoistWebhooks();

app.MapWebhook("/webhooks/stripe", "stripe", async (WebhookEvent webhook, OrderService orders) =>
{
    var stripeEvent = webhook.ReadJson<StripeEvent>();
    await orders.HandleAsync(stripeEvent!);
    return Results.Ok();
});
```

The handler runs only for a request with a valid signature. It gets the verified event, with the raw body and the provider's event id. The app refuses to start if a source has no signing secret.

## Providers

| Method | Provider | Checks |
|---|---|---|
| `AddStripe` | Stripe | `Stripe-Signature` (HMAC-SHA256 of `timestamp.body`), timestamp tolerance, event id from the JSON `id` |
| `AddGitHub` | GitHub | `X-Hub-Signature-256`, delivery id from `X-GitHub-Delivery` |
| `AddShopify` | Shopify | `X-Shopify-Hmac-Sha256` (Base64), id from `X-Shopify-Webhook-Id` |
| `AddSlack` | Slack | `X-Slack-Signature` over `v0:timestamp:body`, timestamp tolerance |
| `AddTwilio` | Twilio | `X-Twilio-Signature` over the URL and form fields, or `bodySHA256` for JSON |
| `AddStandardWebhooks` | [Standard Webhooks](https://www.standardwebhooks.com/): Svix, Clerk, Resend and others | `webhook-*` or `svix-*` headers, `whsec_` secrets, timestamp tolerance |
| `AddHmac` | Any other HMAC scheme | Header, algorithm (SHA-1 to SHA-512), hex or Base64, prefix, optional timestamp |

```csharp
webhooks.AddHmac("acme",
    signature: s =>
    {
        s.SignatureHeader = "X-Acme-Signature";
        s.Prefix = "sha512=";
        s.Algorithm = HmacAlgorithm.Sha512;
        s.TimestampHeader = "X-Acme-Timestamp";   // signs "{timestamp}.{body}" and checks the tolerance
        s.EventIdHeader = "X-Acme-Delivery";
    },
    configure: o => o.Secrets.Add(builder.Configuration["Acme:Secret"]!));
```

For a scheme that isn't HMAC (such as an Ed25519 signature), implement `IWebhookSignatureVerifier` and register it with `webhooks.Add("name", new MyVerifier(), o => ...)`.

## Ways to handle webhooks

**Minimal APIs**: use `MapWebhook`, or add `.WithWebhook("source")` to any endpoint or route group.

```csharp
app.MapPost("/hooks/github", (WebhookEvent webhook) => Results.Ok()).WithWebhook("github");
```

**A handler class**, resolved from dependency injection for each event:

```csharp
public sealed class ShopifyOrders(AppDb db) : IWebhookHandler
{
    public async Task HandleAsync(WebhookEvent webhook, CancellationToken cancellationToken)
    {
        var order = webhook.ReadJson<ShopifyOrder>();
        // ...
    }
}

app.MapWebhook<ShopifyOrders>("/webhooks/shopify", "shopify");
```

**Controllers**: put `[Webhook("source")]` on an action or controller, and read the event from `HttpContext`.

```csharp
using Microsoft.AspNetCore.Mvc;

[ApiController, Route("webhooks/github")]
public sealed class GitHubWebhookController : ControllerBase
{
    [HttpPost, Webhook("github")]
    public IActionResult Receive()
    {
        var webhook = HttpContext.GetWebhookEvent()!;
        return Ok();
    }
}
```

**Manual**: call `IWebhookReceiver` from your own code, for example in a custom endpoint or middleware.

```csharp
app.MapPost("/custom", async (HttpContext context, IWebhookReceiver receiver) =>
{
    var result = await receiver.ReceiveAsync(context, "stripe");
    if (!result.Succeeded)
    {
        return Results.Problem(statusCode: result.StatusCode, detail: result.Message);
    }

    // result.Event is the verified event
    return Results.Ok();
});
```

`UseJoistWebhooks()` must be in the pipeline. If it isn't, endpoints marked as webhooks answer `500` rather than run unverified.

## What happens

| Situation | Response |
|---|---|
| Valid signature | Handler runs; its response is returned |
| Missing or wrong signature | `401` ProblemDetails; the handler doesn't run |
| Timestamp outside the tolerance (5 minutes) | `401` |
| Body larger than `MaxBodySize` (1 MiB) | `413` |
| Same event id delivered again | `200` with `Webhook-Duplicate: true`; the handler doesn't run |
| Same event id while the first delivery is still running | `409` with `Retry-After`, so the provider retries later |
| Handler returns 5xx or throws | The event isn't marked as done, so the provider's retry runs it again |
| Background processing | `202` at once; the handler runs from a queue |

- **Duplicates** are detected per source and tenant using the provider's event id, for 3 days (`DeduplicationWindow`). Turn it off per source with `Deduplicate = false`.
- **Replays**: for providers without an event id, an identical signed request is refused within the tolerance window (`PreventReplay`).
- **Secret rotation**: list both secrets in `Secrets`. A request signed with either one is accepted.
- **Behind a proxy**, Twilio signs the public URL. Set `PublicUrl`, or use forwarded headers.
- `Events.OnRejected`, `OnProcessed`, `OnFailed` and `OnDeadLettered` let you log or alert. Metrics are published on the meter `Joist.AspNetCore.Webhooks`: `joist.webhooks.received`, `joist.webhooks.processed` and `joist.webhooks.duration`.

## Background processing, retries and dead letters

Providers expect an answer within a few seconds. For slow handlers, answer `202` at once and process the event from a queue:

```csharp
webhooks.AddStripe("stripe", o =>
{
    o.Secrets.Add(stripeSecret);
    o.Processing = WebhookProcessing.Background;
    o.MaxAttempts = 5;                         // then the event goes to the dead-letter store
    o.RetryDelay = TimeSpan.FromSeconds(2);    // doubles after each attempt, up to MaxRetryDelay
});
```

The handler is the same endpoint, called again from the background with a copy of the request. `webhook.IsBackground` and `webhook.Attempt` tell you where you are. Failed events go to the dead-letter store. Admin endpoints let you list, inspect, retry and delete them; protect them like any admin API:

```csharp
app.MapWebhookDeadLetters("/admin/webhooks/dead-letters").RequireAuthorization("admin");
```

The queue and the dead-letter store are in memory by default. Queued events are lost if the process stops, and the provider then retries them because they were never marked done. Implement `IWebhookQueue` or `IWebhookDeadLetterStore` to keep them in durable storage.

## Multi-tenant secrets

When each customer has their own signing secret, resolve it per request. The tenant comes from the `{tenant}` route value by default, or from `TenantSelector`.

```csharp
webhooks.AddStripe("stripe", o => o.SecretResolver = async ctx =>
{
    var tenants = ctx.Services.GetRequiredService<TenantStore>();
    return [await tenants.GetStripeSecretAsync(ctx.Tenant!, ctx.CancellationToken)];
});

app.MapWebhook("/webhooks/{tenant}/stripe", "stripe", (WebhookEvent webhook) => Results.Ok());
```

A request signed with one tenant's secret is rejected on another tenant's URL. Event ids are tracked per tenant.

## Running more than one instance

Duplicate detection uses the `IIdempotencyStore` from [`Joist.AspNetCore.Idempotency`](https://www.nuget.org/packages/Joist.AspNetCore.Idempotency). The default store is in memory. For several servers, use the Redis store, so a redelivery that reaches another server is still detected:

```csharp
builder.Services.AddJoistWebhooks(webhooks => webhooks.AddStripe("stripe", stripeSecret));
builder.Services.AddJoistRedisIdempotencyStore("localhost:6379");   // Joist.AspNetCore.Idempotency.Redis
```
