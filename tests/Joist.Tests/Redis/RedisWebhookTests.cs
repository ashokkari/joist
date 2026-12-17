using System.Net;
using System.Text;
using Joist.AspNetCore.Webhooks;
using Joist.Tests.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests.Redis;

/// <summary>Webhook deduplication across servers, using the Redis idempotency store.</summary>
public class RedisWebhookTests
{
    private const string Secret = "whsec_test";
    private readonly string _prefix = RedisTestServer.UniquePrefix("webhooks");

    private static HttpRequestMessage Delivery(string eventId)
    {
        var body = $"{{\"id\":\"{eventId}\",\"type\":\"invoice.paid\"}}";
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Stripe-Signature", Signatures.Stripe(body, Secret, DateTimeOffset.UtcNow));
        return request;
    }

    private Task<TestApp> Server(Func<Task> handler) => TestApp.StartAsync(
        s => s.AddJoistWebhooks(w => w.AddStripe("stripe", Secret))
            .AddJoistRedisIdempotencyStore(RedisTestServer.Configuration!, o => o.KeyPrefix = _prefix),
        a =>
        {
            a.UseJoistWebhooks();
            a.MapWebhook("/webhooks/stripe", "stripe", async () =>
            {
                await handler();
                return Results.Ok();
            });
        });

    [RedisFact]
    public async Task A_redelivery_to_another_server_is_recognized_as_a_duplicate()
    {
        var runs = 0;
        await using var first = await Server(() => { Interlocked.Increment(ref runs); return Task.CompletedTask; });
        await using var second = await Server(() => { Interlocked.Increment(ref runs); return Task.CompletedTask; });

        var original = await first.Client.SendAsync(Delivery("evt_redis_1"));
        var redelivery = await second.Client.SendAsync(Delivery("evt_redis_1"));

        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        Assert.Equal(HttpStatusCode.OK, redelivery.StatusCode);
        Assert.Equal("true", redelivery.Headers.GetValues("Webhook-Duplicate").Single());
        Assert.Equal(1, runs);
    }

    [RedisFact]
    public async Task Simultaneous_deliveries_to_two_servers_run_the_handler_once()
    {
        var runs = 0;
        var release = new TaskCompletionSource();
        async Task Slow()
        {
            Interlocked.Increment(ref runs);
            await release.Task;
        }

        await using var first = await Server(Slow);
        await using var second = await Server(Slow);

        var a = first.Client.SendAsync(Delivery("evt_redis_2"));
        var b = second.Client.SendAsync(Delivery("evt_redis_2"));
        var conflict = await Task.WhenAny(a, b);
        release.SetResult();
        var statuses = new[] { (await a).StatusCode, (await b).StatusCode }.Order().ToArray();

        Assert.Equal(HttpStatusCode.Conflict, (await conflict).StatusCode);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);
        Assert.Equal(1, runs);
    }
}
