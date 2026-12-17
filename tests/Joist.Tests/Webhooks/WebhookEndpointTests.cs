using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Joist.AspNetCore.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests.Webhooks;

public class WebhookEndpointTests
{
    private const string StripeSecret = "whsec_test";
    private const string GitHubSecret = "gh-secret";

    private static HttpRequestMessage StripeRequest(string path, string eventId, string? secret = StripeSecret, DateTimeOffset? at = null, string type = "invoice.paid")
    {
        var body = $"{{\"id\":\"{eventId}\",\"type\":\"{type}\",\"data\":{{\"object\":{{\"amount_paid\":4200}}}}}}";
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (secret is not null)
        {
            request.Headers.Add("Stripe-Signature", Signatures.Stripe(body, secret, at ?? DateTimeOffset.UtcNow));
        }

        return request;
    }

    private static HttpRequestMessage GitHubRequest(string path, string delivery, string body = "{\"action\":\"opened\"}", string secret = GitHubSecret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signatures.GitHub(body, secret));
        request.Headers.Add("X-GitHub-Delivery", delivery);
        request.Headers.Add("X-GitHub-Event", "pull_request");
        return request;
    }

    private sealed record StripeEvent(string Id, string Type);

    [Fact]
    public async Task A_valid_webhook_runs_the_handler_with_the_bound_body_and_event()
    {
        var seen = new ConcurrentBag<string>();
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddStripe("stripe", StripeSecret)),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/stripe", "stripe", (StripeEvent body, WebhookEvent webhook) =>
                {
                    seen.Add($"{body.Type}:{webhook.EventId}:{webhook.Source}:{webhook.Attempt}");
                    return Results.Ok(new { received = true });
                });
            });

        var response = await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["invoice.paid:evt_1:stripe:1"], seen);
    }

    [Fact]
    public async Task Bad_missing_and_stale_signatures_are_rejected_without_running_the_handler()
    {
        var runs = 0;
        var rejections = new ConcurrentBag<WebhookFailureReason>();
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w
                .AddStripe("stripe", StripeSecret)
                .Configure(o => o.Events.OnRejected = r => { rejections.Add(r.Reason); return Task.CompletedTask; })),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/stripe", "stripe", () => { Interlocked.Increment(ref runs); return Results.Ok(); });
            });

        var wrongSecret = await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_1", secret: "whsec_other"));
        var unsigned = await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_2", secret: null));
        var stale = await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_3", at: DateTimeOffset.UtcNow.AddMinutes(-10)));

        Assert.All([wrongSecret, unsigned, stale], r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        Assert.Equal(0, runs);
        Assert.Equal(
            new[] { WebhookFailureReason.InvalidSignature, WebhookFailureReason.MissingSignature, WebhookFailureReason.TimestampOutOfRange }.Order(),
            rejections.Order());
    }

    [Fact]
    public async Task A_redelivered_event_is_acknowledged_without_running_the_handler_again()
    {
        var runs = 0;
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddGitHub("github", GitHubSecret)),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/github", "github", () => { Interlocked.Increment(ref runs); return Results.Ok(); });
            });

        var first = await app.Client.SendAsync(GitHubRequest("/webhooks/github", "delivery-1"));
        var again = await app.Client.SendAsync(GitHubRequest("/webhooks/github", "delivery-1"));
        var other = await app.Client.SendAsync(GitHubRequest("/webhooks/github", "delivery-2"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("true", again.Headers.GetValues("Webhook-Duplicate").Single());
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Of_many_concurrent_deliveries_of_one_event_the_handler_runs_once()
    {
        var runs = 0;
        var release = new TaskCompletionSource();
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddStripe("stripe", StripeSecret)),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/stripe", "stripe", async () =>
                {
                    Interlocked.Increment(ref runs);
                    await release.Task;
                    return Results.Ok();
                });
            });

        var requests = Enumerable.Range(0, 20).Select(_ => app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_same"))).ToList();
        while (Volatile.Read(ref runs) == 0)
        {
            await Task.Delay(10);
        }

        // Hold the first delivery until every duplicate has been answered, however slow the machine.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (requests.Count(r => r.IsCompleted) < 19 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        release.SetResult();
        var statuses = (await Task.WhenAll(requests)).Select(r => r.StatusCode).ToList();

        Assert.Equal(1, runs);
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(19, statuses.Count(s => s == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_failed_handler_lets_the_provider_retry_the_same_event()
    {
        var attempts = 0;
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddStripe("stripe", StripeSecret)),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/stripe", "stripe", () =>
                    Interlocked.Increment(ref attempts) == 1 ? Results.StatusCode(503) : Results.Ok());
            });

        var failed = await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_retry"));
        var retried = await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_retry"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.False(retried.Headers.Contains("Webhook-Duplicate"));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Rotated_secrets_are_all_accepted()
    {
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddStripe("stripe", o => o.Secrets.AddRange(["whsec_old", "whsec_new"]))),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/stripe", "stripe", () => Results.Ok());
            });

        Assert.Equal(HttpStatusCode.OK, (await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_a", "whsec_old"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_b", "whsec_new"))).StatusCode);
    }

    [Fact]
    public async Task Tenants_have_their_own_secrets_and_their_own_event_ids()
    {
        var secrets = new Dictionary<string, string> { ["acme"] = "whsec_acme", ["globex"] = "whsec_globex" };
        var handled = new ConcurrentBag<string>();
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddStripe("stripe", o => o.SecretResolver = ctx =>
                ValueTask.FromResult<IReadOnlyList<string>>(ctx.Tenant is { } t && secrets.TryGetValue(t, out var secret) ? [secret] : []))),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/{tenant}/stripe", "stripe", (WebhookEvent e) => { handled.Add($"{e.Tenant}:{e.EventId}"); return Results.Ok(); });
            });

        var acme = await app.Client.SendAsync(StripeRequest("/webhooks/acme/stripe", "evt_1", "whsec_acme"));
        var globex = await app.Client.SendAsync(StripeRequest("/webhooks/globex/stripe", "evt_1", "whsec_globex"));
        var crossTenant = await app.Client.SendAsync(StripeRequest("/webhooks/globex/stripe", "evt_2", "whsec_acme"));
        var unknown = await app.Client.SendAsync(StripeRequest("/webhooks/initech/stripe", "evt_3", "whsec_acme"));

        Assert.Equal(HttpStatusCode.OK, acme.StatusCode);
        Assert.Equal(HttpStatusCode.OK, globex.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, crossTenant.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(new[] { "acme:evt_1", "globex:evt_1" }, handled.Order());
    }

    [Fact]
    public async Task Requests_without_an_event_id_are_protected_from_replay()
    {
        var runs = 0;
        const string body = "command=%2Fdeploy&text=prod";
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddSlack("slack", "slack-secret")),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/slack/commands", "slack", () => { Interlocked.Increment(ref runs); return Results.Ok(); });
            });

        var (ts, signature) = Signatures.Slack(body, "slack-secret", DateTimeOffset.UtcNow);
        HttpRequestMessage Signed()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/slack/commands") { Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded") };
            request.Headers.Add("X-Slack-Request-Timestamp", ts);
            request.Headers.Add("X-Slack-Signature", signature);
            return request;
        }

        var first = await app.Client.SendAsync(Signed());
        var replay = await app.Client.SendAsync(Signed());

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Webhook-Duplicate").Single());
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Bodies_over_the_limit_get_413()
    {
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddGitHub("github", GitHubSecret).Configure(o => o.MaxBodySize = 100)),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/github", "github", () => Results.Ok());
            });

        var response = await app.Client.SendAsync(GitHubRequest("/webhooks/github", "d", "{\"x\":\"" + new string('a', 200) + "\"}"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Without_the_middleware_the_handler_refuses_to_run()
    {
        var runs = 0;
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddGitHub("github", GitHubSecret)),
            a => a.MapWebhook("/webhooks/github", "github", () => { runs++; return Results.Ok(); }));

        var response = await app.Client.SendAsync(GitHubRequest("/webhooks/github", "d"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task A_source_without_a_secret_fails_at_startup()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddStripe("stripe", (string?)null)),
            a => a.UseJoistWebhooks()));

        Assert.Contains("'stripe' has no signing secret", error.ToString());
    }

    public sealed class Hits
    {
        public ConcurrentBag<string> Values { get; } = [];
    }

    public sealed class OrderHandler(Hits hits) : IWebhookHandler
    {
        public Task HandleAsync(WebhookEvent webhook, CancellationToken cancellationToken)
        {
            hits.Values.Add("handler:" + webhook.ReadJson<StripeEvent>()!.Type);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_handler_class_gets_services_from_dependency_injection()
    {
        await using var app = await TestApp.StartAsync(
            s => s.AddSingleton<Hits>().AddJoistWebhooks(w => w.AddStripe("stripe", StripeSecret)),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook<OrderHandler>("/webhooks/stripe", "stripe");
            });

        var response = await app.Client.SendAsync(StripeRequest("/webhooks/stripe", "evt_h", type: "checkout.session.completed"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["handler:checkout.session.completed"], app.Services.GetRequiredService<Hits>().Values);
    }

    [Fact]
    public async Task Controllers_use_the_Webhook_attribute()
    {
        await using var app = await TestApp.StartAsync(
            s =>
            {
                s.AddSingleton<Hits>();
                s.AddControllers().AddApplicationPart(typeof(GitHubWebhookController).Assembly);
                s.AddJoistWebhooks(w => w.AddGitHub("github", GitHubSecret));
            },
            a =>
            {
                a.UseJoistWebhooks();
                a.MapControllers();
            });

        var ok = await app.Client.SendAsync(GitHubRequest("/mvc/github", "delivery-mvc"));
        var duplicate = await app.Client.SendAsync(GitHubRequest("/mvc/github", "delivery-mvc"));
        var forged = await app.Client.SendAsync(GitHubRequest("/mvc/github", "delivery-x", secret: "nope"));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("opened:delivery-mvc", (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seen").GetString());
        Assert.True(duplicate.Headers.Contains("Webhook-Duplicate"));
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        Assert.Single(app.Services.GetRequiredService<Hits>().Values);
    }

    [Fact]
    public async Task The_receiver_verifies_requests_in_custom_code()
    {
        await using var app = await TestApp.StartAsync(
            s => s.AddJoistWebhooks(w => w.AddGitHub("github", GitHubSecret)),
            a => a.MapPost("/custom", async (HttpContext context, IWebhookReceiver receiver) =>
            {
                var result = await receiver.ReceiveAsync(context, "github");
                if (!result.Succeeded)
                {
                    return Results.StatusCode(result.StatusCode);
                }

                // The body can still be read after verification.
                var text = await new StreamReader(context.Request.Body).ReadToEndAsync();
                return Results.Text($"{result.Event!.EventId}|{text}");
            }));

        var ok = await app.Client.SendAsync(GitHubRequest("/custom", "d-7"));
        var bad = await app.Client.SendAsync(GitHubRequest("/custom", "d-8", secret: "nope"));

        Assert.Equal("d-7|{\"action\":\"opened\"}", await ok.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
    }
}

[ApiController]
[Route("mvc/github")]
public sealed class GitHubWebhookController(WebhookEndpointTests.Hits hits) : ControllerBase
{
    [HttpPost]
    [Webhook("github")]
    public IActionResult Post([FromBody] JsonElement payload)
    {
        var seen = $"{payload.GetProperty("action").GetString()}:{HttpContext.GetWebhookEvent()!.EventId}";
        hits.Values.Add(seen);
        return Ok(new { seen });
    }
}
