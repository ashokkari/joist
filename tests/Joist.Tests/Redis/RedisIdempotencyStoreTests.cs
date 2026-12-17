using System.Net;
using System.Text;
using Joist.AspNetCore.Idempotency;
using Joist.AspNetCore.Idempotency.Redis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Joist.Tests.Redis;

public sealed class RedisIdempotencyStoreTests : IAsyncLifetime
{
    private static readonly TimeSpan Lock = TimeSpan.FromSeconds(30);

    private readonly string _prefix = RedisTestServer.UniquePrefix("idempotency");
    private ConnectionMultiplexer? _first;
    private ConnectionMultiplexer? _second;

    public Task InitializeAsync()
    {
        if (RedisTestServer.Unavailable is null)
        {
            _first = RedisTestServer.Connect();
            _second = RedisTestServer.Connect();
        }

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_first is not null)
        {
            await _first.DisposeAsync();
        }

        if (_second is not null)
        {
            await _second.DisposeAsync();
        }
    }

    private RedisIdempotencyStore Store(ConnectionMultiplexer redis) => new(redis, new RedisIdempotencyStoreOptions { KeyPrefix = _prefix });

    private static IdempotencyRecord Record(string fingerprint = "fp") => new()
    {
        Fingerprint = fingerprint,
        StatusCode = 201,
        ContentType = "application/json",
        Headers = new(StringComparer.OrdinalIgnoreCase) { ["Location"] = ["/items/1"], ["ETag"] = ["\"a\"", null] },
        Body = Encoding.UTF8.GetBytes("{\"id\":1}"),
    };

    [RedisFact]
    public async Task Of_many_concurrent_claims_on_two_instances_exactly_one_starts()
    {
        var stores = new[] { Store(_first!), Store(_second!) };

        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(i =>
            stores[i % 2].TryBeginAsync("key", "fp", Lock)));

        Assert.Equal(1, results.Count(r => r.Status == IdempotencyStatus.Started));
        Assert.Equal(99, results.Count(r => r.Status == IdempotencyStatus.InProgress));
    }

    [RedisFact]
    public async Task A_completed_response_is_replayed_from_another_instance()
    {
        var first = Store(_first!);
        Assert.Equal(IdempotencyStatus.Started, (await first.TryBeginAsync("key", "fp", Lock)).Status);
        await first.CompleteAsync("key", Record(), TimeSpan.FromMinutes(5));

        var result = await Store(_second!).TryBeginAsync("key", "fp", Lock);

        Assert.Equal(IdempotencyStatus.Completed, result.Status);
        var record = result.Record!;
        Assert.Equal(("fp", 201, "application/json"), (record.Fingerprint, record.StatusCode, record.ContentType));
        Assert.Equal(new[] { "/items/1" }, record.Headers["location"]);
        Assert.Equal(new string?[] { "\"a\"", null }, record.Headers["ETag"]);
        Assert.Equal("{\"id\":1}", Encoding.UTF8.GetString(record.Body));
    }

    [RedisFact]
    public async Task Release_frees_a_claim_but_never_deletes_a_stored_response()
    {
        var store = Store(_first!);
        await store.TryBeginAsync("claimed", "fp", Lock);
        await store.ReleaseAsync("claimed");
        Assert.Equal(IdempotencyStatus.Started, (await store.TryBeginAsync("claimed", "fp", Lock)).Status);

        await store.TryBeginAsync("done", "fp", Lock);
        await store.CompleteAsync("done", Record(), TimeSpan.FromMinutes(5));
        await store.ReleaseAsync("done");
        Assert.Equal(IdempotencyStatus.Completed, (await store.TryBeginAsync("done", "fp", Lock)).Status);
    }

    [RedisFact]
    public async Task Claims_and_responses_expire()
    {
        var store = Store(_first!);
        await store.TryBeginAsync("claim", "fp", TimeSpan.FromMilliseconds(200));
        await store.TryBeginAsync("response", "fp", Lock);
        await store.CompleteAsync("response", Record(), TimeSpan.FromMilliseconds(200));

        await Task.Delay(600);

        Assert.Equal(IdempotencyStatus.Started, (await store.TryBeginAsync("claim", "fp", Lock)).Status);
        Assert.Equal(IdempotencyStatus.Started, (await store.TryBeginAsync("response", "fp", Lock)).Status);
    }

    [RedisFact]
    public async Task A_request_retried_on_two_app_instances_at_once_runs_once()
    {
        var runs = 0;
        var release = new TaskCompletionSource();

        async Task<TestApp> StartInstance(ConnectionMultiplexer redis) => await TestApp.StartAsync(
            s => s.AddSingleton<IConnectionMultiplexer>(redis)
                .AddJoistIdempotency()
                .AddJoistRedisIdempotencyStore(o => o.KeyPrefix = _prefix),
            app =>
            {
                app.UseJoistIdempotency();
                app.MapPost("/orders", async () =>
                {
                    var n = Interlocked.Increment(ref runs);
                    await release.Task;
                    return TypedResults.Created($"/orders/{n}", new { id = n });
                }).WithIdempotency();
            });

        await using var a = await StartInstance(_first!);
        await using var b = await StartInstance(_second!);
        var instances = new[] { a, b };

        HttpRequestMessage Order() => new(HttpMethod.Post, "/orders") { Headers = { { "Idempotency-Key", "order-42" } } };

        var sends = Enumerable.Range(0, 20).Select(i => instances[i % 2].Client.SendAsync(Order())).ToList();
        while (Volatile.Read(ref runs) == 0)
        {
            await Task.Delay(10);
        }

        // Hold the first request until every retry has been answered, however slow the machine.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (sends.Count(s => s.IsCompleted) < 19 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        release.SetResult();
        var responses = await Task.WhenAll(sends);

        Assert.Equal(1, runs);
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(19, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        // Afterwards, both instances replay the stored response.
        foreach (var instance in instances)
        {
            var replay = await instance.Client.SendAsync(Order());
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
            Assert.Equal("true", replay.Headers.GetValues("Idempotent-Replayed").Single());
            Assert.Equal("/orders/1", replay.Headers.Location?.ToString());
            Assert.Equal("{\"id\":1}", await replay.Content.ReadAsStringAsync());
        }

        Assert.Equal(1, runs);
    }

    [Fact]
    public void Registration_replaces_the_in_memory_store_in_either_order_and_explains_a_missing_connection()
    {
        foreach (var services in new[]
        {
            new ServiceCollection().AddJoistIdempotency().AddJoistRedisIdempotencyStore(),
            new ServiceCollection().AddJoistRedisIdempotencyStore().AddJoistIdempotency(),
        })
        {
            Assert.Single(services, d => d.ServiceType == typeof(IIdempotencyStore));
            using var provider = services.BuildServiceProvider();

            // Only the Redis store needs a connection, so this shows it is the one registered.
            var ex = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IIdempotencyStore>());
            Assert.Contains("needs an IConnectionMultiplexer", ex.Message);
        }
    }
}
