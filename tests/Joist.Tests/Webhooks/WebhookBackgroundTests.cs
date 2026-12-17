using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Joist.AspNetCore.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests.Webhooks;

public class WebhookBackgroundTests
{
    private static HttpRequestMessage Delivery(string id, string body = "{\"action\":\"created\"}")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signatures.GitHub(body, "s"));
        request.Headers.Add("X-GitHub-Delivery", id);
        return request;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for background processing.");
            await Task.Delay(20);
        }
    }

    private static Action<IServiceCollection> Services(Action<WebhookSourceOptions>? configure = null, Action<WebhookOptions>? options = null) => s =>
        s.AddJoistWebhooks(w => w
            .AddGitHub("github", o =>
            {
                o.Secrets.Add("s");
                o.Processing = WebhookProcessing.Background;
                o.RetryDelay = TimeSpan.FromMilliseconds(10);
                configure?.Invoke(o);
            })
            .Configure(o => options?.Invoke(o)));

    [Fact]
    public async Task Background_events_are_acknowledged_at_once_and_retried_until_they_succeed()
    {
        var attempts = new ConcurrentBag<(int Attempt, bool Background, string Body)>();
        await using var app = await TestApp.StartAsync(Services(), a =>
        {
            a.UseJoistWebhooks();
            a.MapWebhook("/webhooks/github", "github", (WebhookEvent e, JsonElement body) =>
            {
                attempts.Add((e.Attempt, e.IsBackground, body.GetProperty("action").GetString()!));
                if (e.Attempt < 3)
                {
                    throw new InvalidOperationException("Downstream is down.");
                }

                return Results.Ok();
            });
        });

        var response = await app.Client.SendAsync(Delivery("d-1"));
        await WaitUntil(() => attempts.Count == 3);
        var duplicate = await app.Client.SendAsync(Delivery("d-1"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(new[] { 1, 2, 3 }, attempts.Select(a => a.Attempt).Order());
        Assert.All(attempts, a => Assert.True(a.Background));
        Assert.All(attempts, a => Assert.Equal("created", a.Body));
        Assert.True(duplicate.Headers.Contains("Webhook-Duplicate"));
    }

    [Fact]
    public async Task Events_that_keep_failing_are_dead_lettered_and_can_be_retried()
    {
        var fail = true;
        var handled = 0;
        var deadLettered = new ConcurrentBag<string>();
        await using var app = await TestApp.StartAsync(
            Services(o => o.MaxAttempts = 2, o => o.Events.OnDeadLettered = d => { deadLettered.Add(d.Webhook.EventId!); return Task.CompletedTask; }),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/github", "github", () =>
                {
                    if (Volatile.Read(ref fail))
                    {
                        return Results.StatusCode(500);
                    }

                    Interlocked.Increment(ref handled);
                    return Results.Ok();
                });
                a.MapWebhookDeadLetters("/admin/webhooks/dead-letters");
            });

        await app.Client.SendAsync(Delivery("d-dead"));
        await WaitUntil(() => !deadLettered.IsEmpty);

        var list = await app.Client.GetFromJsonAsync<JsonElement>("/admin/webhooks/dead-letters?source=github");
        var item = list.EnumerateArray().Single();
        Assert.Equal("d-dead", item.GetProperty("eventId").GetString());
        Assert.Equal(2, item.GetProperty("attempts").GetInt32());
        Assert.Contains("500", item.GetProperty("lastError").GetString());
        Assert.Equal("{\"action\":\"created\"}", item.GetProperty("body").GetString());

        Volatile.Write(ref fail, false);
        var retry = await app.Client.PostAsync($"/admin/webhooks/dead-letters/{item.GetProperty("id").GetString()}/retry", null);
        await WaitUntil(() => Volatile.Read(ref handled) == 1);

        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.Empty((await app.Client.GetFromJsonAsync<JsonElement>("/admin/webhooks/dead-letters")).EnumerateArray());
    }

    [Fact]
    public async Task A_full_queue_asks_the_provider_to_retry()
    {
        var release = new TaskCompletionSource();
        await using var app = await TestApp.StartAsync(
            Services(options: o => { o.BackgroundQueueCapacity = 1; o.BackgroundConcurrency = 1; }),
            a =>
            {
                a.UseJoistWebhooks();
                a.MapWebhook("/webhooks/github", "github", async () => { await release.Task; return Results.Ok(); });
            });

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            statuses.Add((await app.Client.SendAsync(Delivery("d-" + i))).StatusCode);
        }

        release.SetResult();
        Assert.Contains(HttpStatusCode.Accepted, statuses);
        Assert.Contains(HttpStatusCode.ServiceUnavailable, statuses);
    }
}
