using Joist.AI.Budgets;
using Joist.AI.Budgets.Redis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Joist.Tests.Redis;

public sealed class RedisAIUsageStoreTests : IAsyncLifetime
{
    // A hash tag per test run keeps the run's keys together, as the default prefix does.
    private readonly string _prefix = "{" + RedisTestServer.UniquePrefix("ai") + "}:";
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
    public async Task Concurrent_reservations_on_two_instances_never_exceed_the_limit()
    {
        var stores = new[] { Store(_first!), Store(_second!) };
        var checks = new[] { Check("tenant", 1.00m) };

        var results = await Task.WhenAll(Enumerable.Range(0, 300).Select(async i =>
            await stores[i % 2].TryReserveAsync(checks, 0.01m)));

        Assert.Equal(100, results.Count(r => r.Succeeded));
        Assert.Equal(new AIBudgetBalance(0, 1.00m), await stores[0].GetBalanceAsync("tenant"));
    }

    [RedisFact]
    public async Task A_call_is_reserved_on_all_of_its_budgets_or_on_none()
    {
        var store = Store(_first!);
        await store.CommitAsync(await store.TryReserveAsync([Check("user", 1m)], 0.4m), 0.4m);

        var result = await store.TryReserveAsync([Check("total", 10m), Check("user", 1m)], 0.7m);

        Assert.False(result.Succeeded);
        Assert.Equal("user", result.RejectedBy!.Key);
        Assert.Equal(new AIBudgetBalance(0.4m, 0), result.RejectedBalance);
        Assert.Equal(new AIBudgetBalance(0, 0), await store.GetBalanceAsync("total"));
    }

    [RedisFact]
    public async Task Commit_replaces_the_estimate_with_the_actual_cost_and_release_spends_nothing()
    {
        var store = Store(_first!);
        var checks = new[] { Check("a", 5m), Check("b", 5m) };

        var committed = await store.TryReserveAsync(checks, 0.5m);
        var released = await store.TryReserveAsync(checks, 0.25m);
        Assert.Equal(new AIBudgetBalance(0, 0.75m), await store.GetBalanceAsync("b"));

        await store.CommitAsync(committed, 0.3m);
        await store.ReleaseAsync(released);

        Assert.Equal(new AIBudgetBalance(0.3m, 0), await store.GetBalanceAsync("a"));
        Assert.Equal(new AIBudgetBalance(0.3m, 0), await store.GetBalanceAsync("b"));
    }

    [RedisFact]
    public async Task Small_costs_add_up_exactly()
    {
        var store = Store(_first!);
        var checks = new[] { Check("tiny", 1m) };

        for (var i = 0; i < 1000; i++)
        {
            await store.CommitAsync(await store.TryReserveAsync(checks, 0.000002m), 0.000001234m);
        }

        Assert.Equal(new AIBudgetBalance(0.001234m, 0), await store.GetBalanceAsync("tiny"));
    }

    [RedisFact]
    public async Task Counters_expire_when_their_period_ends()
    {
        var store = Store(_first!);
        // Wide enough that a slow CI machine reads the counter before it expires.
        var check = new AIBudgetCheck("day", 1m, DateTimeOffset.UtcNow.AddSeconds(3));
        await store.CommitAsync(await store.TryReserveAsync([check], 0.5m), 0.5m);
        Assert.Equal(0.5m, (await store.GetBalanceAsync("day")).Spent);

        await Task.Delay(3500);

        Assert.Equal(new AIBudgetBalance(0, 0), await store.GetBalanceAsync("day"));
    }

    [RedisFact]
    public async Task A_flag_is_set_once_across_instances()
    {
        var until = DateTimeOffset.UtcNow.AddMinutes(1);

        Assert.True(await Store(_first!).TrySetFlagAsync("alert", until));
        Assert.False(await Store(_second!).TrySetFlagAsync("alert", until));
        Assert.False(await Store(_first!).TrySetFlagAsync("alert", until));
    }

    [RedisFact]
    public async Task Chat_clients_on_two_instances_share_one_tenant_budget()
    {
        var model = new FixedCostModel();
        var options = new AIBudgetOptions();
        options.Prices.Add("gpt-test", input: 0m, output: 10m);
        // Each call reserves 1,000 output tokens at 10 per million = 0.01. Room for 10 calls a day.
        options.PerTenant.PerDay = 0.1m;

        using var a = new BudgetChatClient(model, options, Store(_first!));
        using var b = new BudgetChatClient(model, options, Store(_second!));
        var clients = new[] { a, b };

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(async i =>
        {
            using var scope = AIUsageScope.Begin(tenant: "acme");
            try
            {
                await clients[i % 2].GetResponseAsync([new(ChatRole.User, "q")], new ChatOptions { MaxOutputTokens = 1000 });
                return true;
            }
            catch (AIUsageLimitException)
            {
                return false;
            }
        }));

        Assert.Equal(10, results.Count(ok => ok));
        Assert.Equal(10, model.Calls);
    }

    [Fact]
    public void Registration_replaces_the_in_memory_store_in_either_order_and_explains_a_missing_connection()
    {
        static void Budgets(AIBudgetOptions o) => o.Total.PerDay = 1m;

        foreach (var services in new[]
        {
            new ServiceCollection().AddJoistAIBudgets(Budgets).AddJoistRedisAIUsageStore(),
            new ServiceCollection().AddJoistRedisAIUsageStore().AddJoistAIBudgets(Budgets),
        })
        {
            Assert.Single(services, d => d.ServiceType == typeof(IAIUsageStore));
            using var provider = services.BuildServiceProvider();

            // Only the Redis store needs a connection, so this shows it is the one registered.
            var ex = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IAIUsageStore>());
            Assert.Contains("needs an IConnectionMultiplexer", ex.Message);
        }
    }

    [Fact]
    public void Amounts_are_stored_in_billionths_and_huge_limits_mean_no_limit()
    {
        Assert.Equal(1_234, RedisAIUsageStore.ToUnits(0.000001234m));
        Assert.Equal(1, RedisAIUsageStore.ToUnits(0.0000000005m));
        Assert.Equal(long.MaxValue, RedisAIUsageStore.ToUnits(decimal.MaxValue / 2));
    }

    /// <summary>Answers after a short delay and reports 1,000 output tokens.</summary>
    private sealed class FixedCostModel : IChatClient
    {
        private int _calls;

        public int Calls => _calls;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(50, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = "gpt-test",
                Usage = new UsageDetails { InputTokenCount = 0, OutputTokenCount = 1000 },
            };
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
