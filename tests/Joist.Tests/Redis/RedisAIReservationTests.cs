using Joist.AI.Budgets;
using Joist.AI.Budgets.Redis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Joist.Tests.Redis;

/// <summary>Reservation lifecycle, top-ups and failure handling of the Redis budget store.</summary>
public sealed class RedisAIReservationTests : IAsyncLifetime
{
    private readonly string _prefix = "{" + RedisTestServer.UniquePrefix("air") + "}:";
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

    private RedisAIUsageStore Store(ConnectionMultiplexer redis) => new(redis, new RedisAIUsageStoreOptions { KeyPrefix = _prefix });

    private static AIBudgetCheck Check(string key, decimal limit) => new(key, limit, DateTimeOffset.UtcNow.AddMinutes(10));

    [RedisFact]
    public async Task Another_instance_releases_an_expired_reservation_and_a_late_commit_only_adds_its_cost()
    {
        var crashed = Store(_first!);
        var survivor = Store(_second!);
        var reservation = await crashed.TryReserveAsync(
            new AIBudgetReservationRequest([Check("tenant", 1m)], 0.4m) { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) });
        var live = await crashed.TryReserveAsync(
            new AIBudgetReservationRequest([Check("tenant", 1m)], 0.1m) { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) });
        Assert.Equal(new AIBudgetBalance(0, 0.5m), await survivor.GetBalanceAsync("tenant"));

        Assert.Equal(1, await survivor.RecoverExpiredReservationsAsync());
        Assert.Equal(0, await crashed.RecoverExpiredReservationsAsync());
        Assert.Equal(new AIBudgetBalance(0, 0.1m), await survivor.GetBalanceAsync("tenant"));

        await crashed.CommitAsync(reservation, 0.3m);
        await crashed.CommitAsync(reservation, 0.3m);
        await crashed.ReleaseAsync(live);
        await crashed.ReleaseAsync(live);
        Assert.Equal(new AIBudgetBalance(0.3m, 0), await survivor.GetBalanceAsync("tenant"));
    }

    [RedisFact]
    public async Task A_retried_reservation_is_reserved_once_and_settling_twice_counts_once()
    {
        var request = new AIBudgetReservationRequest([Check("a", 1m), Check("b", 1m)], 0.4m) { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) };

        var first = await Store(_first!).TryReserveAsync(request);
        var retry = await Store(_second!).TryReserveAsync(request);
        Assert.True(first.Succeeded && retry.Succeeded);
        Assert.Equal(new AIBudgetBalance(0, 0.4m), await Store(_first!).GetBalanceAsync("b"));

        await Store(_first!).CommitAsync(first, 0.25m);
        await Store(_second!).CommitAsync(retry, 0.25m);
        await Store(_second!).ReleaseAsync(first);
        Assert.Equal(new AIBudgetBalance(0.25m, 0), await Store(_first!).GetBalanceAsync("a"));
        Assert.Equal(new AIBudgetBalance(0.25m, 0), await Store(_first!).GetBalanceAsync("b"));
    }

    [RedisFact]
    public async Task Top_ups_raise_the_limit_once_per_operation_and_lifetime_counters_never_expire()
    {
        var lifetime = new AIBudgetCheck("credit", 0m, AIBudgetCheck.Never);
        var store = Store(_first!);

        Assert.False((await store.TryReserveAsync([lifetime], 0.01m)).Succeeded);
        Assert.True(await store.AddTopUpAsync("credit", 0.05m, AIBudgetCheck.Never, "payment-1"));
        Assert.False(await Store(_second!).AddTopUpAsync("credit", 0.05m, AIBudgetCheck.Never, "payment-1"));
        Assert.True(await store.AddTopUpAsync("credit", 0.05m, AIBudgetCheck.Never, "payment-2"));

        var reservation = await store.TryReserveAsync([lifetime], 0.08m);
        Assert.True(reservation.Succeeded);
        var refused = await store.TryReserveAsync([lifetime], 0.03m);
        Assert.Equal(new AIBudgetBalance(0, 0.08m) { TopUp = 0.1m }, refused.RejectedBalance);

        await store.CommitAsync(reservation, 0.07m);
        Assert.Equal(new AIBudgetBalance(0.07m, 0) { TopUp = 0.1m }, await store.GetBalanceAsync("credit"));
        Assert.Null(await _first!.GetDatabase().KeyTimeToLiveAsync(_prefix + "credit"));
    }

    [RedisFact]
    public async Task Soft_limits_are_counted_but_never_refuse()
    {
        var store = Store(_first!);
        var soft = new AIBudgetCheck("soft", AIBudgetCheck.NoLimit, DateTimeOffset.UtcNow.AddMinutes(10));

        for (var i = 0; i < 5; i++)
        {
            var reservation = await store.TryReserveAsync([soft], 1000m);
            Assert.True(reservation.Succeeded);
            await store.CommitAsync(reservation, 1000m);
        }

        Assert.Equal(5000m, (await store.GetBalanceAsync("soft")).Spent);
    }

    [RedisFact]
    public async Task Many_concurrent_calls_on_shared_and_separate_budgets_stay_exact()
    {
        var stores = new[] { Store(_first!), Store(_second!) };
        var total = Check("total", 3.00m);
        var tenants = new[] { Check("tenant:a", 2.00m), Check("tenant:b", 2.00m) };
        long committedUnits = 0;
        var committedByTenant = new long[2];

        var accepted = await Task.WhenAll(Enumerable.Range(0, 800).Select(async i =>
        {
            var store = stores[i % 2];
            var tenant = i % 3 == 0 ? 1 : 0;
            var request = new AIBudgetReservationRequest([total, tenants[tenant]], 0.01m) { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) };
            var reservation = await store.TryReserveAsync(request);
            if (!reservation.Succeeded)
            {
                return false;
            }

            // Retries and duplicate settles must not change the counts.
            if (i % 4 == 0)
            {
                await stores[(i + 1) % 2].TryReserveAsync(request);
            }

            if (i % 5 == 0)
            {
                await store.ReleaseAsync(reservation);
            }
            else
            {
                var actualUnits = 1 + i % 9; // 0.001 to 0.009
                await store.CommitAsync(reservation, actualUnits / 1000m);
                await stores[(i + 1) % 2].CommitAsync(reservation, actualUnits / 1000m);
                Interlocked.Add(ref committedUnits, actualUnits);
                Interlocked.Add(ref committedByTenant[tenant], actualUnits);
            }

            return true;
        }));

        Assert.InRange(accepted.Count(ok => ok), 300, 800);
        var totalBalance = await stores[0].GetBalanceAsync("total");
        Assert.Equal(new AIBudgetBalance(committedUnits / 1000m, 0), totalBalance);
        Assert.True(totalBalance.Spent <= 3.00m);
        for (var t = 0; t < 2; t++)
        {
            var balance = await stores[1].GetBalanceAsync(tenants[t].Key);
            Assert.Equal(new AIBudgetBalance(committedByTenant[t] / 1000m, 0), balance);
            Assert.True(balance.Spent <= 2.00m);
        }
    }

    [RedisFact]
    public async Task Chat_clients_share_prepaid_credit_across_instances()
    {
        var options = new AIBudgetOptions();
        options.Prices.Add("gpt-test", input: 0m, output: 10m);
        options.PerTenant.Lifetime = 0m;
        var services = new ServiceCollection()
            .AddSingleton<IConnectionMultiplexer>(_first!)
            .AddJoistAIBudgets(o => { o.Prices.Add("gpt-test", 0m, 10m); o.PerTenant.Lifetime = 0m; })
            .AddJoistRedisAIUsageStore(o => o.KeyPrefix = _prefix);
        await using var provider = services.BuildServiceProvider();
        var topUps = provider.GetRequiredService<AIBudgetTopUps>();
        await topUps.AddAsync(AIBudgetTarget.ForTenant("acme"), AIBudgetPeriod.Lifetime, 0.05m, "order-7");

        using var a = new BudgetChatClient(new OneThousandTokens(), options, Store(_first!));
        using var b = new BudgetChatClient(new OneThousandTokens(), options, Store(_second!));
        var calls = 0;
        foreach (var client in Enumerable.Repeat(new[] { a, b }, 5).SelectMany(x => x))
        {
            using var scope = AIUsageScope.Begin(tenant: "acme");
            try
            {
                await client.GetResponseAsync([new(ChatRole.User, "q")], new ChatOptions { MaxOutputTokens = 1000 });
                calls++;
            }
            catch (AIUsageLimitException)
            {
            }
        }

        // Each call reserves and spends 1,000 output tokens at 10 per million = 0.01.
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task An_unreachable_redis_fails_closed_or_open_as_configured()
    {
        await using var down = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:1,abortConnect=false,connectTimeout=200,connectRetry=0,asyncTimeout=500,syncTimeout=500");
        var model = new OneThousandTokens();

        var closed = new AIBudgetOptions();
        closed.Prices.Add("gpt-test", 0m, 10m);
        closed.Total.PerDay = 1m;
        using (var client = new BudgetChatClient(model, closed, new RedisAIUsageStore(down)))
        {
            var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync([new(ChatRole.User, "q")]));
            Assert.Equal(AIUsageLimitReason.StoreUnavailable, ex.Reason);
            Assert.IsAssignableFrom<RedisException>(ex.InnerException);
            Assert.Equal(0, model.Calls);
        }

        var open = new AIBudgetOptions { OnStoreFailure = AIStoreFailureMode.FailOpen };
        open.Prices.Add("gpt-test", 0m, 10m);
        open.Total.PerDay = 1m;
        using (var client = new BudgetChatClient(model, open, new RedisAIUsageStore(down)))
        {
            var response = await client.GetResponseAsync([new(ChatRole.User, "q")]);
            Assert.Equal("ok", response.Text);
            Assert.Equal(1, model.Calls);
        }
    }

    /// <summary>Answers with 1,000 output tokens.</summary>
    private sealed class OneThousandTokens : IChatClient
    {
        private int _calls;

        public int Calls => _calls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = "gpt-test",
                Usage = new UsageDetails { InputTokenCount = 0, OutputTokenCount = 1000 },
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "gpt-test") : null;

        public void Dispose()
        {
        }
    }
}
