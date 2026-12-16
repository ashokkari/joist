using Joist.AI.Budgets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Joist.Tests;

public sealed class AIBudgetTests
{
    /// <summary>A model that answers "ok" and reports fixed token counts.</summary>
    private sealed class FakeModel(long input = 1000, long output = 500, bool reportUsage = true, TimeSpan delay = default) : IChatClient
    {
        private int _calls;

        public int Calls => _calls;

        public ChatOptions? LastOptions { get; private set; }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            LastOptions = options;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = options?.ModelId ?? "gpt-test",
                Usage = reportUsage ? new UsageDetails { InputTokenCount = input, OutputTokenCount = output } : null,
            };
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "o") { ModelId = options?.ModelId ?? "gpt-test" };
            yield return new ChatResponseUpdate(ChatRole.Assistant, "k");
            if (reportUsage)
            {
                yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = input, OutputTokenCount = output })] };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "gpt-test") : null;

        public void Dispose()
        {
        }
    }

    // gpt-test: 1,000 input + 500 output tokens = 1000 * 2 / 1M + 500 * 8 / 1M = 0.006 per call.
    private static AIBudgetOptions Options(Action<AIBudgetOptions>? configure = null)
    {
        var options = new AIBudgetOptions();
        options.Prices.Add("gpt-test", input: 2m, output: 8m);
        options.Prices.Add("gpt-cheap", input: 0.2m, output: 0.8m);
        configure?.Invoke(options);
        return options;
    }

    private static readonly ChatMessage[] Hello = [new(ChatRole.User, "Hello")];

    [Fact]
    public async Task Calls_are_priced_and_added_to_the_scope()
    {
        var records = new List<AIUsageRecord>();
        using var client = new BudgetChatClient(new FakeModel(), Options(o => o.OnUsage = (r, _) => { records.Add(r); return default; }));

        using var scope = AIUsageScope.Begin(tenant: "acme", user: "ann", feature: "support");
        await client.GetResponseAsync(Hello);
        await client.GetResponseAsync([new(ChatRole.User, "Something else")]);

        Assert.Equal(2, scope.Calls);
        Assert.Equal(2000, scope.InputTokens);
        Assert.Equal(1000, scope.OutputTokens);
        Assert.Equal(0.012m, scope.Cost);
        Assert.Equal(2, records.Count);
        var record = records[0];
        Assert.Equal(("gpt-test", "acme", "ann", "support", 0.006m, false), (record.Model, record.Tenant, record.User, record.Feature, record.Cost, record.IsEstimated));
    }

    [Fact]
    public async Task Cached_input_tokens_use_the_cached_price()
    {
        var options = new AIBudgetOptions();
        options.Prices.Add("gpt-test", input: 2m, output: 8m, cachedInput: 0.5m);
        using var client = new BudgetChatClient(new CachingModel(), options);
        using var scope = AIUsageScope.Begin();

        await client.GetResponseAsync(Hello);

        // 600 uncached at 2, 400 cached at 0.5, 100 output at 8, per million.
        Assert.Equal((600 * 2m + 400 * 0.5m + 100 * 8m) / 1_000_000m, scope.Cost);
    }

    [Fact]
    public void Longest_price_prefix_wins()
    {
        var prices = new AIPriceTable().Add("gpt-4.1", 2m, 8m).Add("gpt-4.1-mini", 0.4m, 1.6m);

        Assert.True(prices.TryFind("gpt-4.1-mini-2025-04-14", out var mini));
        Assert.True(prices.TryFind("GPT-4.1-2025-04-14", out var full));
        Assert.False(prices.TryFind("claude-x", out _));
        Assert.Equal(0.4m, mini.Input);
        Assert.Equal(2m, full.Input);
    }

    [Fact]
    public async Task Tenant_budget_refuses_calls_before_they_are_sent()
    {
        var model = new FakeModel();
        // A call costs 0.006 but reserves about 0.0082 while it runs (up to 1,024 output tokens), so after two
        // calls (0.012 spent) a third doesn't fit in 0.02.
        using var client = new BudgetChatClient(model, Options(o => o.PerTenant.PerDay = 0.02m));

        using var _ = AIUsageScope.Begin(tenant: "acme");
        await client.GetResponseAsync(Hello);
        await client.GetResponseAsync([new(ChatRole.User, "2")]);
        var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync([new(ChatRole.User, "3")]));

        Assert.Equal(AIUsageLimitReason.BudgetExceeded, ex.Reason);
        Assert.Equal(AIBudgetLevel.Tenant, ex.Budget!.Level);
        Assert.Equal(0.012m, ex.Budget.Spent);
        Assert.Contains("tenant 'acme' daily budget", ex.Message);
        Assert.Equal(2, model.Calls);
    }

    [Fact]
    public async Task Concurrent_calls_cannot_overspend_the_same_budget()
    {
        var model = new FakeModel(input: 0, output: 1000, delay: TimeSpan.FromMilliseconds(50));
        // Reserved estimate per call: about 2 input tokens + 1,000 output tokens = just over 0.008. Room for 10.
        using var client = new BudgetChatClient(model, Options(o => o.Total.PerDay = 0.0805m));

        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(async i =>
        {
            try
            {
                await client.GetResponseAsync([new(ChatRole.User, "q")], new ChatOptions { MaxOutputTokens = 1000 });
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
    public async Task Per_tenant_overrides_and_users_have_separate_budgets()
    {
        using var client = new BudgetChatClient(new FakeModel(), Options(o =>
        {
            o.PerTenant.PerDay = 0.001m;
            o.ForTenant("big", perDay: 1m);
            o.PerUser.PerDay = 0.02m;
        }));

        using (AIUsageScope.Begin(tenant: "small"))
        {
            await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync(Hello));
        }

        using (AIUsageScope.Begin(tenant: "big", user: "ann"))
        {
            await client.GetResponseAsync(Hello);
        }

        using (AIUsageScope.Begin(tenant: "big", user: "bob"))
        {
            await client.GetResponseAsync(Hello);
        }
    }

    [Fact]
    public async Task Repeated_identical_calls_are_stopped()
    {
        using var client = new BudgetChatClient(new FakeModel(), Options(o => o.MaxIdenticalCallsPerScope = 2));
        using var _ = AIUsageScope.Begin();

        await client.GetResponseAsync(Hello);
        await client.GetResponseAsync(Hello);
        var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync(Hello));

        Assert.Equal(AIUsageLimitReason.RepeatedCall, ex.Reason);
        await client.GetResponseAsync([new(ChatRole.User, "Different")]);
    }

    [Fact]
    public async Task Calls_per_scope_are_limited_and_reset_with_a_new_scope()
    {
        using var client = new BudgetChatClient(new FakeModel(), Options(o => o.MaxCallsPerScope = 2));

        using (AIUsageScope.Begin())
        {
            await client.GetResponseAsync([new(ChatRole.User, "1")]);
            await client.GetResponseAsync([new(ChatRole.User, "2")]);
            var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync([new(ChatRole.User, "3")]));
            Assert.Equal(AIUsageLimitReason.TooManyCalls, ex.Reason);
        }

        using (AIUsageScope.Begin())
        {
            await client.GetResponseAsync([new(ChatRole.User, "1")]);
        }
    }

    [Fact]
    public async Task Switches_to_the_fallback_model_near_the_limit()
    {
        var model = new FakeModel();
        using var client = new BudgetChatClient(model, Options(o =>
        {
            o.Total.PerDay = 0.02m;
            o.FallbackModel = "gpt-cheap";
            o.FallbackAt = 0.25;
        }));
        using var scope = AIUsageScope.Begin();

        await client.GetResponseAsync([new(ChatRole.User, "1")]);
        Assert.Null(model.LastOptions?.ModelId);

        await client.GetResponseAsync([new(ChatRole.User, "2")]);
        Assert.Equal("gpt-cheap", model.LastOptions?.ModelId);
        Assert.Equal(0.006m + 0.0006m, scope.Cost);
    }

    [Fact]
    public async Task Alert_fires_once_per_budget_and_period()
    {
        var alerts = new List<AIBudgetAlert>();
        using var client = new BudgetChatClient(new FakeModel(), Options(o =>
        {
            o.Total.PerDay = 0.05m;
            o.AlertAt = 0.2;
            o.OnBudgetAlert = (a, _) => { alerts.Add(a); return default; };
        }));

        for (var i = 0; i < 4; i++)
        {
            await client.GetResponseAsync([new(ChatRole.User, i.ToString())]);
        }

        var alert = Assert.Single(alerts);
        Assert.Equal(0.012m, alert.Budget.Spent);
        Assert.Equal(AIBudgetPeriod.Day, alert.Budget.Period);
    }

    [Fact]
    public async Task Failed_calls_release_their_reservation()
    {
        var store = new InMemoryAIUsageStore();
        using var client = new BudgetChatClient(new ThrowingModel(), Options(o => o.Total.PerDay = 1m), store);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetResponseAsync(Hello));

        var status = await new ServiceCollection()
            .AddSingleton<IAIUsageStore>(store)
            .AddJoistAIBudgets(o => { o.Prices.Add("gpt-test", 2m, 8m); o.Total.PerDay = 1m; })
            .BuildServiceProvider()
            .GetRequiredService<AIBudgetStatus>()
            .GetAsync();
        var budget = Assert.Single(status);
        Assert.Equal((0m, 0m, 1m), (budget.Spent, budget.Reserved, budget.Remaining));
    }

    [Fact]
    public async Task Unpriced_models_are_refused_unless_allowed()
    {
        using var strict = new BudgetChatClient(new FakeModel(), new AIBudgetOptions());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => strict.GetResponseAsync(Hello));
        Assert.Contains("Prices.Add(\"gpt-test\"", ex.Message);

        using var lenient = new BudgetChatClient(new FakeModel(), new AIBudgetOptions { RequirePrices = false });
        using var scope = AIUsageScope.Begin();
        await lenient.GetResponseAsync(Hello);
        Assert.Equal((1, 0m), (scope.Calls, scope.Cost));
    }

    [Fact]
    public async Task Usage_is_estimated_when_the_provider_reports_none()
    {
        using var client = new BudgetChatClient(new FakeModel(reportUsage: false), Options());
        using var scope = AIUsageScope.Begin();

        await client.GetResponseAsync([new(ChatRole.User, new string('x', 400))]);

        Assert.True(scope.HasEstimates);
        Assert.Equal(104, scope.InputTokens);   // (400 characters + 16 for the message) / 4
        Assert.Equal(1, scope.OutputTokens);    // "ok"
    }

    [Fact]
    public async Task Streaming_calls_are_counted_from_their_usage_update()
    {
        using var client = new BudgetChatClient(new FakeModel(), Options(o => o.Total.PerDay = 1m));
        using var scope = AIUsageScope.Begin();

        var text = string.Empty;
        await foreach (var update in client.GetStreamingResponseAsync(Hello))
        {
            text += update.Text;
        }

        Assert.Equal("ok", text);
        Assert.Equal((1, 0.006m, false), (scope.Calls, scope.Cost, scope.HasEstimates));
    }

    [Fact]
    public async Task Budgets_reset_with_the_utc_day()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 23, 59, 0, TimeSpan.Zero));
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(time)
            .AddJoistAIBudgets(o => { o.Prices.Add("gpt-test", 2m, 8m); o.Total.PerDay = 0.01m; });
        services.AddChatClient(new FakeModel()).UseJoistBudgets();
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IChatClient>();

        await client.GetResponseAsync(Hello);
        await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync([new(ChatRole.User, "2")]));

        time.Advance(TimeSpan.FromMinutes(2));
        await client.GetResponseAsync([new(ChatRole.User, "3")]);
        var budget = Assert.Single(await provider.GetRequiredService<AIBudgetStatus>().GetAsync());
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero), budget.ResetsAt);
    }

    [Fact]
    public void UseJoistBudgets_without_registration_explains_what_is_missing()
    {
        var services = new ServiceCollection();
        services.AddChatClient(new FakeModel()).UseJoistBudgets();
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IChatClient>());
        Assert.Contains("AddJoistAIBudgets", ex.Message);
    }

    private sealed class CachingModel : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = "gpt-test-2026-01-01",
                Usage = new UsageDetails { InputTokenCount = 1000, CachedInputTokenCount = 400, OutputTokenCount = 100 },
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "gpt-test") : null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingModel : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("provider down");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("provider down");

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "gpt-test") : null;

        public void Dispose()
        {
        }
    }
}
